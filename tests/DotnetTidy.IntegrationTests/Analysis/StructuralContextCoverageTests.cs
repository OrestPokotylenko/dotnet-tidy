using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Xml.Linq;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.IntegrationTests.Classification;
using DotnetTidy.IntegrationTests.Infrastructure;

namespace DotnetTidy.IntegrationTests.Analysis;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class StructuralContextCoverageTests
{
    private static readonly BuildContext _debug = new("Debug", "AnyCPU");

    private static TemporaryProject Create(TemporaryDotnetWorkspace workspace, string body, string source) =>
        TemporaryProject.Create(workspace.RootPath, "App",
            XDocument.Parse($"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
                  {body}
                </Project>
                """), new Dictionary<string, string> { ["Main.cs"] = source });

    [Fact]
    public async Task ReorderedPackageImportsChangeSdkUsageAndInvalidateEvidence()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        ClassificationTestProjects.PackTool(workspace, "Probe", files: new Dictionary<string, byte[]>
        {
            ["ref/net10.0/Probe.dll"] = RemovalEvidenceTests.CompileReferenceAssembly()
        });
        foreach (string id in new[] { "First", "Last" })
        {
            ClassificationTestProjects.PackTool(workspace, id, files: new Dictionary<string, byte[]>
            {
                [$"build/{id}.props"] = Encoding.UTF8.GetBytes($"<Project><PropertyGroup><Pick>{id}</Pick></PropertyGroup></Project>"),
                [$"build/{id}.targets"] = Encoding.UTF8.GetBytes($"<Project><PropertyGroup><DefineConstants>{id}</DefineConstants></PropertyGroup></Project>")
            });
        }
        var app = Create(workspace, """
            <ItemGroup>
              <PackageReference Include="First" Version="1.0.0"/>
              <PackageReference Include="Last" Version="1.0.0"/>
              <PackageReference Include="Probe" Version="1.0.0"/>
              <Compile Include="Extra.src" Condition="'$(Pick)'=='Last'"/>
            </ItemGroup>
            """, "#if Last\npublic class Usage { public Probe.Marker M; }\n#endif");
        await File.WriteAllTextAsync(Path.Combine(app.DirectoryPath, "Extra.src"), "public class Extra { public Probe.Marker M; }", ct);
        await workspace.RestoreSuccessfullyAsync(app);
        var assets = await File.ReadAllBytesAsync(app.AssetsFilePath, ct);
        var request = new DependencyAnalysisRequest(workspace.RootPath, app.ProjectPath, Contexts: [_debug]);

        async Task<bool> UsesProbeAsync()
        {
            var build = await DotnetCommand.RunAsync(workspace.RootPath,
                ["build", app.ProjectPath, "--no-restore", "-t:Rebuild", "-p:UseSharedCompilation=false"],
                workspace.EnvironmentVariables, ct);
            build.EnsureSuccess();
            using var stream = File.OpenRead(Path.Combine(app.DirectoryPath, "bin", "Debug", "net10.0", "App.dll"));
            using PEReader pe = new(stream);
            var reader = pe.GetMetadataReader();
            return reader.AssemblyReferences.Any(reference => reader.GetString(reader.GetAssemblyReference(reference).Name) == "Probe");
        }

        Assert.False(await UsesProbeAsync());
        var control = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        var positive = Assert.Single(Assert.Single(control.Projects).Outcomes);
        Assert.True(positive.Status == ContextStatus.Satisfied, positive.Reason);
        Assert.Equal(RemovalCoverage.Complete, control.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, control.Coverage);

        foreach (string extension in new[] { "props", "targets" })
        {
            string file = Path.Combine(app.DirectoryPath, "obj", "App.csproj.nuget.g." + extension);
            string original = await File.ReadAllTextAsync(file, ct);
            foreach (string change in new[] { "reverse", "duplicate", "missing" })
            {
                var xml = XDocument.Parse(original);
                var group = Assert.Single(xml.Root!.Elements(), element => element.Name.LocalName == "ImportGroup");
                var items = group.Elements().ToArray();
                Assert.Equal(2, items.Length);
                if (change == "reverse")
                {
                    group.ReplaceNodes(items.Reverse().ToArray());
                }
                else if (change == "duplicate")
                {
                    group.Add(new XElement(items[0]));
                }
                else
                {
                    items[0].Remove();
                }

                xml.Save(file);
                if (change == "reverse")
                {
                    Assert.True(await UsesProbeAsync());
                }
                Assert.Equal(assets, await File.ReadAllBytesAsync(app.AssetsFilePath, ct));
                var result = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
                var project = Assert.Single(result.Projects);
                var outcome = Assert.Single(project.Outcomes);
                Assert.Equal(ContextStatus.Failed, outcome.Status);
                Assert.Contains(change == "reverse" ? "import order or path differs" : "import count differs", outcome.Reason);
                Assert.Equal(RemovalCoverage.Incomplete, result.StructuralCoverage);
                Assert.Null(outcome.Evidence);
                Assert.Empty(project.Classification!.Declarations);
            }
            await File.WriteAllTextAsync(file, original, ct);
        }
    }

    [Fact]
    public async Task DependencyOrderAppliesToInnerAndOuterGroupsAcrossFrameworks()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        ClassificationTestProjects.PackTool(workspace, "Trans", "buildTransitive/Trans.props");
        ClassificationTestProjects.PackTool(workspace, "Apex", "build/Apex.props", "Trans");
        ClassificationTestProjects.PackTool(workspace, "Outer", "buildMultiTargeting/Outer.targets");
        ClassificationTestProjects.PackTool(workspace, "Second", "buildMultiTargeting/Second.targets");
        string fallback = Directory.CreateDirectory(Path.Combine(workspace.RootPath, "fallback")).FullName;
        var seed = TemporaryProject.Create(workspace.RootPath, "Seed", XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
              <ItemGroup><PackageReference Include="Trans" Version="1.0.0"/></ItemGroup>
            </Project>
            """), new Dictionary<string, string>());
        var restore = await DotnetCommand.RunAsync(workspace.RootPath,
            ["restore", seed.ProjectPath, "--configfile", workspace.NuGetConfigPath, "--packages", fallback],
            workspace.EnvironmentVariables, ct);
        restore.EnsureSuccess();
        var app = Create(workspace, """
            <PropertyGroup><TargetFramework/><TargetFrameworks>net10.0;netstandard2.1</TargetFrameworks>
              <RestoreFallbackFolders>$(MSBuildProjectDirectory)/../fallback</RestoreFallbackFolders>
            </PropertyGroup>
            <ItemGroup>
              <PackageReference Include="Apex" Version="1.0.0"/>
              <PackageReference Include="Outer" Version="1.0.0"/>
              <PackageReference Include="Second" Version="1.0.0"/>
            </ItemGroup>
            """, "public class App {}");
        await workspace.RestoreSuccessfullyAsync(app);
        var request = new DependencyAnalysisRequest(workspace.RootPath, app.ProjectPath, Contexts: [_debug]);
        Assert.False(Directory.Exists(Path.Combine(workspace.PackageCachePath, "trans")));
        var control = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        var positive = Assert.Single(Assert.Single(control.Projects).Outcomes);
        Assert.True(positive.Status == ContextStatus.Satisfied, positive.Reason);
        Assert.Equal(2, positive.Evaluations.Count);
        foreach (string extension in new[] { "props", "targets" })
        {
            string file = Path.Combine(app.DirectoryPath, "obj", "App.csproj.nuget.g." + extension);
            var xml = XDocument.Load(file);
            var groups = xml.Root!.Elements().Where(item => item.Name.LocalName == "ImportGroup").ToArray();
            Assert.Equal(extension == "props" ? 2 : 1, groups.Length);
            if (extension == "props")
            {
                Assert.Contains("fallback", xml.Root!.Value);
                Assert.All(groups, group => Assert.Contains("Trans.props", group.Elements().First().Attribute("Project")!.Value));
            }
            groups[0].ReplaceNodes(groups[0].Elements().Reverse().ToArray());
            xml.Save(file);
            var invalid = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
            Assert.Contains("import order or path differs", Assert.Single(Assert.Single(invalid.Projects).Outcomes).Reason);
            await workspace.RestoreSuccessfullyAsync(app);
        }
    }

    [Theory]
    [InlineData("sln")]
    [InlineData("slnx")]
    public async Task ReconcilesSdkSolutionPlatformsWithoutChangingStandaloneSpelling(string format)
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        var app = Create(workspace, """
            <Target Name="RecordMapping" BeforeTargets="CoreCompile" Condition="'$(SkipCompilerExecution)'!='true'">
              <WriteLinesToFile File="mapping.txt" Lines="$(Configuration)|$(Platform)" Overwrite="true"/>
            </Target>
            """, "public class App {}");
        await workspace.RestoreSuccessfullyAsync(app);
        string solution = Path.Combine(workspace.RootPath, "Test." + format);
        string text = format == "slnx" ? """
            <Solution>
              <Configurations>
                <BuildType Name="Debug"/><BuildType Name="Ship"/>
                <Platform Name="Any CPU"/><Platform Name="Desk"/>
              </Configurations>
              <Project Path="App/App.csproj">
                <Platform Solution="Ship|Desk" Project="Desk"/>
              </Project>
            </Solution>
            """ : """
            Microsoft Visual Studio Solution File, Format Version 12.00
            # Visual Studio Version 17
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "App", "App\App.csproj", "{601ADAD8-F74A-41C4-B2A7-53421BF0B600}"
            EndProject
            Global
                GlobalSection(SolutionConfigurationPlatforms) = preSolution
                    Debug|Any CPU = Debug|Any CPU
                    Ship|Desk = Ship|Desk
                EndGlobalSection
                GlobalSection(ProjectConfigurationPlatforms) = postSolution
                    {601ADAD8-F74A-41C4-B2A7-53421BF0B600}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                    {601ADAD8-F74A-41C4-B2A7-53421BF0B600}.Debug|Any CPU.Build.0 = Debug|Any CPU
                    {601ADAD8-F74A-41C4-B2A7-53421BF0B600}.Ship|Desk.ActiveCfg = Ship|Desk
                    {601ADAD8-F74A-41C4-B2A7-53421BF0B600}.Ship|Desk.Build.0 = Ship|Desk
                EndGlobalSection
            EndGlobal
            """;
        await File.WriteAllTextAsync(solution, text, ct);
        BuildContext spaced = new("Debug", "Any CPU");
        BuildContext ship = new("Ship", "Desk");
        foreach (var context in new[] { spaced, ship })
        {
            var build = await DotnetCommand.RunAsync(workspace.RootPath,
                ["build", solution, "--no-restore", "-c", context.Configuration, "-p:Platform=" + context.Platform,
                    "-p:UseSharedCompilation=false"], workspace.EnvironmentVariables, ct);
            build.EnsureSuccess();
            var observed = await File.ReadAllTextAsync(Path.Combine(app.DirectoryPath, "mapping.txt"), ct);
            Assert.Equal(context == spaced ? _debug : ship, BuildContext.Parse(observed.Trim()));
        }
        int count = 0;
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, SolutionPath: solution, Contexts: [_debug, spaced, _debug, ship]),
            progress => count += progress.Stage == AnalysisProgressStage.ProjectEvaluated ? 1 : 0, ct);
        var outcomes = Assert.Single(result.Projects).Outcomes;
        Assert.All(outcomes, item => Assert.True(item.Status == ContextStatus.Satisfied, item.Reason));
        Assert.Equal(2, count);
        Assert.Equal(new[] { _debug, spaced, ship }, outcomes.Select(item => item.Mapping.Requested));
        Assert.Equal(new[] { _debug, _debug, ship }, outcomes.Select(item => item.Mapping.Effective));
        Assert.Equal(outcomes[0].Mapping.Selection, outcomes[1].Mapping.Selection);
        Assert.Equal(RemovalCoverage.Complete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);

        var standalone = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, app.ProjectPath, Contexts: [_debug, spaced]), ct: ct);
        Assert.Equal(new[] { _debug, spaced }, Assert.Single(standalone.Projects).Outcomes.Select(item => item.Mapping.Effective));
    }

    [Fact]
    public async Task RequiresEveryProjectToDischargeEveryDistinctObligationWithEvidence()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        var app = Create(workspace, "", "public class App {}");
        var otherApp = TemporaryProject.Create(workspace.RootPath, "Other", XDocument.Load(app.ProjectPath),
            new Dictionary<string, string> { ["Other.cs"] = "public class Other {}" });
        await workspace.RestoreSuccessfullyAsync(app);
        await workspace.RestoreSuccessfullyAsync(otherApp);
        string solution = Path.Combine(workspace.RootPath, "Test.slnx");
        await File.WriteAllTextAsync(solution, """
            <Solution>
              <Project Path="App/App.csproj"/>
              <Project Path="Other/Other.csproj"/>
            </Solution>
            """, ct);
        BuildContext release = new("Release", "AnyCPU");
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, SolutionPath: solution, Contexts: [_debug, release]), ct: ct);
        string a = app.ProjectPath;
        string b = otherApp.ProjectPath;
        var primary = Assert.Single(result.Projects, project => project.ProjectPath == a);
        var other = Assert.Single(result.Projects, project => project.ProjectPath == b);
        var first = primary.Outcomes[0];
        var second = primary.Outcomes[1];
        var excluded = new ContextOutcome(ProjectMapping.Candidate(solution, a, release,
            second.Mapping.Selection!, new("NoSuch", "Platform")), ContextStatus.Excluded);
        ProjectAnalysisResult Project(string name, params ContextOutcome[] outcomes) =>
            primary with
            {
                ProjectPath = name,
                Outcomes = outcomes
            };
        Assert.All(primary.Outcomes, item => Assert.True(item.Status == ContextStatus.Satisfied, item.Reason));
        var evidence = Assert.IsType<StructuralEvidence>(first.Evidence);
        Assert.Throws<InvalidDataException>(() => ContextOutcome.Satisfied(other.Outcomes[0].Mapping, evidence));
        var failed = first with { Status = ContextStatus.Failed };
        Assert.Throws<InvalidDataException>(() => failed.ForAlias(first.Mapping));
        Assert.Throws<InvalidDataException>(() => first.ForAlias(second.Mapping));
        Assert.Throws<InvalidDataException>(() => first.ForAlias(other.Outcomes[0].Mapping));
        Assert.Throws<InvalidDataException>(() => ContextOutcome.Satisfied(second.Mapping, evidence));
        Assert.Throws<InvalidDataException>(() => ContextOutcome.Satisfied(excluded.Mapping, evidence));
        string targets = Path.Combine(app.DirectoryPath, "obj", "App.csproj.nuget.g.targets");
        var artifacts = Assert.IsAssignableFrom<IDictionary<string, string>>(evidence.Artifacts);
        Assert.Equal(evidence.SnapshotDigest, artifacts[app.AssetsFilePath]);
        Assert.Throws<NotSupportedException>(() => artifacts[app.AssetsFilePath] = artifacts[targets]);
        foreach (var value in new[] { "fake", new string('A', 64), other.Outcomes[0].Evidence!.SnapshotDigest })
        {
            foreach (string key in artifacts.Keys.Where(key => key != app.AssetsFilePath))
            {
                Assert.Throws<NotSupportedException>(() => artifacts[key] = value);
            }
        }
        Assert.Throws<NotSupportedException>(() => artifacts.Remove(targets));
        Assert.Same(evidence, ContextOutcome.Satisfied(first.Mapping, evidence).Evidence);
        Assert.Equal(RemovalCoverage.Complete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
        Assert.Equal(RemovalCoverage.Unknown, (result with { Requests = [] }).Coverage);
        Assert.Equal(RemovalCoverage.Unknown, (result with { Requests = [] }).StructuralCoverage);

        void Incomplete(params ProjectAnalysisResult[] projects) =>
            Assert.Equal(RemovalCoverage.Incomplete, (result with
            {
                Projects = projects
            }).StructuralCoverage);

        Incomplete(Project(a, first, first), other);
        Incomplete(Project(a, first), Project(b, other.Outcomes[1]));
        Incomplete(Project(a, first, excluded), other);
        Incomplete(Project(a, first, excluded));
        Incomplete(Project(a, first, second with { Evaluations = [] }));
        Incomplete(Project(a, first, new ContextOutcome(second.Mapping, ContextStatus.Satisfied)));
        Incomplete(Project(a, first, second with { Mapping = other.Outcomes[1].Mapping }));
        Incomplete(Project(a, first, second with { Mapping = ProjectMapping.Missing(a, release, "missing") }));
        Incomplete(Project(a, first, second with { Mapping = excluded.Mapping }));
        Incomplete(Project(a, first, excluded with { Mapping = second.Mapping }), other);
        Incomplete(Project(a, first, second with { Status = ContextStatus.Failed }));
        Incomplete(Project(a, first, second with { Reason = "incomplete" }));
        var id = Assert.Single(second.Evaluations);
        foreach (var invalid in new[] { id with { RuntimeIdentifier = "win-x64" }, id with { TargetFramework = "net9.0" },
                     id with { Configuration = "Debug" }, id with { SolutionSelection = _debug } })
        {
            Incomplete(Project(a, first, second with { Evaluations = [invalid] }));
        }
    }
}

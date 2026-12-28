using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.IntegrationTests.Classification;
using DotnetTidy.IntegrationTests.Infrastructure;

namespace DotnetTidy.IntegrationTests.Analysis;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class ContextCoverageTests
{
    private static readonly BuildContext _debug = new("Debug", "AnyCPU");
    private static readonly BuildContext _release = new("Release", "AnyCPU");

    private static TemporaryProject Create(TemporaryDotnetWorkspace workspace, string name, string body = "") =>
        TemporaryProject.Create(workspace.RootPath, name, XDocument.Parse($"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
              {body}
            </Project>
            """), new Dictionary<string, string> { ["Code.cs"] = $"public class {name} {{}}" });

    [Fact]
    public async Task MapsLeafAndRejectsIncorrectChildWithoutContaminatingDebug()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Create(workspace, "Leaf", """
            <PropertyGroup><TargetFramework/><TargetFrameworks>netstandard2.1;net10.0</TargetFrameworks></PropertyGroup>
            """);
        var root = Create(workspace, "Consumer", """
            <ItemGroup><ProjectReference Include="../Leaf/Leaf.csproj"/></ItemGroup>
            """);
        await File.WriteAllTextAsync(Path.Combine(root.DirectoryPath, "Release.cs"),
            "#if RELEASE\npublic class Usage { public Leaf Value; }\n#endif", ct);
        await workspace.RestoreSuccessfullyAsync(root);
        string solution = Path.Combine(workspace.RootPath, "Map.slnx");
        await File.WriteAllTextAsync(solution, """
            <Solution>
              <Configurations><BuildType Name="Debug"/><BuildType Name="Release"/><Platform Name="Any CPU"/></Configurations>
              <Project Path="Leaf/Leaf.csproj">
                <BuildType Solution="Release|*" Project="Debug"/>
                <Platform Solution="Release|*" Project="x64"/>
              </Project>
              <Project Path="Consumer/Consumer.csproj"/>
            </Solution>
            """, ct);
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, SolutionPath: solution, Contexts: [_debug, _release]), ct: ct);
        Assert.Equal(RemovalCoverage.Incomplete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
        var consumer = Assert.Single(result.Projects, item => item.ProjectPath == root.ProjectPath);
        Assert.True(consumer.Outcomes[0].Status == ContextStatus.Satisfied, consumer.Outcomes[0].Reason);
        Assert.Equal(ContextStatus.Unsupported, consumer.Outcomes[1].Status);
        var declaration = Assert.Single(consumer.Classification!.Declarations);
        Assert.Equal(DependencyClassification.PossiblyUnused, declaration.Classification);
        Assert.Equal("Debug", Assert.Single(declaration.Contexts).Context.Configuration);
        var leaf = Assert.Single(result.Projects, item => item.ProjectPath != root.ProjectPath);
        Assert.All(leaf.Outcomes, item => Assert.True(item.Status == ContextStatus.Satisfied, item.Reason));
        Assert.Equal(new BuildContext("Debug", "x64"), leaf.Outcomes[1].Mapping.Effective);
    }

    [Fact]
    public async Task SharedSnapshotSupportsCustomContextAndDetectsReplacement()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var project = Create(workspace, "App");
        var ct = TestContext.Current.CancellationToken;
        await workspace.RestoreSuccessfullyAsync(project);
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, project.ProjectPath, Contexts: [_debug, _debug, new("Production", "arm64")]),
            progress =>
            {
                if (progress.Stage == AnalysisProgressStage.UsageAnalyzed)
                {
                    File.AppendAllText(project.AssetsFilePath, " ");
                }
            }, ct);
        var outcomes = Assert.Single(result.Projects).Outcomes;
        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, item => Assert.Contains("changed during analysis", item.Reason));
        Assert.Equal(RemovalCoverage.Incomplete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
    }

    [Fact]
    public async Task VerifiedUsageAcrossSymbolsItemsAndImportsSurvivesMissingRestore()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Pack(workspace);
        var project = Create(workspace, "Consumer", """
            <PropertyGroup>
              <DefineConstants Condition="'$(Configuration)'=='Release'">$(DefineConstants);FEATURE</DefineConstants>
              <RuntimeIdentifier Condition="'$(Configuration)'=='Rid'">win-x64</RuntimeIdentifier>
              <TargetFramework Condition="'$(Configuration)'=='Framework'">netstandard2.1</TargetFramework>
            </PropertyGroup>
            <ItemGroup>
              <PackageReference Include="Probe" Version="1.0.0" Condition="'$(Configuration)'!='Absent'">
                <ExcludeAssets Condition="'$(Configuration)'=='Exclude'">compile</ExcludeAssets>
                <IncludeAssets Condition="'$(Configuration)'=='Include'">runtime</IncludeAssets>
              </PackageReference>
              <Compile Include="Extra.src" Condition="'$(Configuration)'=='Custom'"/>
            </ItemGroup>
            <Import Project="Imported.props" Condition="'$(Platform)'=='x64'"/>
            """);
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, "Feature.cs"),
            "#if FEATURE\npublic class Feature { public Probe.Marker Value; }\n#endif", ct);
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, "Extra.src"),
            "public class Extra { public Probe.Marker Value; }", ct);
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, "Imported.props"),
            """<Project><ItemGroup><Compile Include="Extra.src"/></ItemGroup></Project>""", ct);
        await workspace.RestoreSuccessfullyAsync(project);

        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(new(workspace.RootPath, project.ProjectPath,
            Contexts: [_debug, _release, new("Custom", "AnyCPU"), new("Debug", "x64"),
                new("Absent", "AnyCPU"), new("Include", "AnyCPU"), new("Exclude", "AnyCPU"),
                new("Rid", "AnyCPU"), new("Framework", "AnyCPU")]), ct: ct);

        var analysis = Assert.Single(result.Projects);
        Assert.All(analysis.Outcomes.Take(4), item => Assert.True(item.Status == ContextStatus.Satisfied, item.Reason));
        Assert.All(analysis.Outcomes.Skip(4), item => Assert.Equal(ContextStatus.Failed, item.Status));
        Assert.Contains("win-x64", analysis.Outcomes[7].Reason);
        Assert.Equal(RemovalCoverage.Incomplete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
        var declaration = Assert.Single(analysis.Classification!.Declarations);
        Assert.Equal(DependencyClassification.Used, declaration.Classification);
        Assert.Equal(4, declaration.Contexts.Count);
        Assert.Single(declaration.Contexts, item => item.Classification == DependencyClassification.PossiblyUnused);
        Assert.Equal(3, declaration.Contexts.Count(item => item.Classification == DependencyClassification.Used));
    }

    private static void Pack(TemporaryDotnetWorkspace workspace, string version = "1.0.0") =>
        ClassificationTestProjects.PackTool(workspace, "Probe", version: version,
            files: new Dictionary<string, byte[]> { ["ref/net10.0/Probe.dll"] = RemovalEvidenceTests.CompileReferenceAssembly() });

    [Fact]
    public async Task SeparateRestoresPreserveVersionsAndProvenAbsence()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Pack(workspace);
        Pack(workspace, "2.0.0");
        var project = Create(workspace, "Consumer", """
            <PropertyGroup>
              <V>1.0.0</V><V Condition="'$(Configuration)'=='Release'">2.0.0</V>
            </PropertyGroup>
            <ItemGroup Condition="'$(Configuration)'!='Absent'">
              <PackageReference Include="Probe" Version="$(V)"/>
            </ItemGroup>
            """);
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, "Directory.Build.props"),
            """
            <Project><PropertyGroup><BaseIntermediateOutputPath>obj/$(Configuration)/</BaseIntermediateOutputPath>
            <DefaultItemExcludes>obj/**</DefaultItemExcludes></PropertyGroup></Project>
            """, ct);
        BuildContext[] contexts = [_debug, _release, new("Absent", "AnyCPU")];
        foreach (var context in contexts)
        {
            var restore = await DotnetCommand.RunAsync(workspace.RootPath,
                ["restore", project.ProjectPath, "--configfile", workspace.NuGetConfigPath, "--packages",
                    workspace.PackageCachePath, $"-p:Configuration={context.Configuration}"], workspace.EnvironmentVariables, ct);
            restore.EnsureSuccess();
        }
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, ".tidyignore"), "Probe", ct);
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, project.ProjectPath, Contexts: contexts), ct: ct);
        var analysis = Assert.Single(result.Projects);
        Assert.All(analysis.Outcomes, item => Assert.True(item.Status == ContextStatus.Satisfied, item.Reason));
        Assert.Equal(RemovalCoverage.Complete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
        var declaration = Assert.Single(analysis.Classification!.Declarations);
        Assert.Equal(DependencyClassification.PossiblyUnused, declaration.Classification);
        Assert.True(declaration.IsModificationAllowed);
        Assert.True(result.Exclusions.Match(declaration)?.IsExclusion);
        Assert.Equal([null, "1.0.0", "2.0.0"], declaration.Contexts.Select(item => item.Version));
        Assert.Equal(DependencyPresence.Absent, declaration.Contexts[0].Presence);
    }

    [Fact]
    public async Task UnverifiedRelationshipsAndMissingMappingsCannotEstablishUsage()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Create(workspace, "Child");
        var root = Create(workspace, "Consumer", """
            <ItemGroup>
              <ProjectReference Include="../Child/Child.csproj">
                <SetPlatform Condition="'$(Configuration)'=='Debug'">Platform=x64</SetPlatform>
              </ProjectReference>
            </ItemGroup>
            """);
        await workspace.RestoreSuccessfullyAsync(root);
        var solution = Path.Combine(workspace.RootPath, "Map.slnx");
        await File.WriteAllTextAsync(solution, """
            <Solution><Project Path="Consumer/Consumer.csproj"/>
            <Project Path="Child/Child.csproj"><Build Solution="*|*" Project="false"/></Project></Solution>
            """, ct);
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, SolutionPath: solution, Contexts: [_debug, _release, new("Missing", "AnyCPU")]), ct: ct);
        Assert.Equal(RemovalCoverage.Incomplete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
        var consumer = Assert.Single(result.Projects, item => item.ProjectPath == root.ProjectPath);
        Assert.Contains("SetPlatform", consumer.Outcomes[0].Reason);
        Assert.Contains("excluded", consumer.Outcomes[1].Reason);
        Assert.Equal(ContextStatus.Missing, consumer.Outcomes[2].Status);
        Assert.Empty(consumer.Classification!.Declarations);
        await File.WriteAllTextAsync(solution, """<Solution><Project Path="Consumer/Consumer.csproj"/></Solution>""", ct);
        var external = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, SolutionPath: solution, Contexts: [_release]), ct: ct);
        Assert.Contains("External", Assert.Single(Assert.Single(external.Projects).Outcomes).Reason);
    }

    [Fact]
    public async Task MultiTargetOuterEvidenceRequiresMatchingRestoreAndImports()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        ClassificationTestProjects.PackTool(workspace, "Outer", "buildMultiTargeting/Outer.props");
        var project = Create(workspace, "Consumer", """
            <PropertyGroup Condition="'$(Configuration)'=='Debug'">
              <TargetFramework/><TargetFrameworks>net10.0;netstandard2.1</TargetFrameworks>
            </PropertyGroup>
            <ItemGroup><PackageReference Include="Outer" Version="1.0.0"/></ItemGroup>
            """);
        await workspace.RestoreSuccessfullyAsync(project);
        var request = new DependencyAnalysisRequest(workspace.RootPath, project.ProjectPath, Contexts: [_debug, _release]);
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        var analysis = Assert.Single(result.Projects);
        Assert.True(analysis.Outcomes[0].Status == ContextStatus.Satisfied, analysis.Outcomes[0].Reason);
        Assert.Equal(ContextStatus.Failed, analysis.Outcomes[1].Status);
        var declaration = Assert.Single(analysis.Classification!.Declarations);
        Assert.Equal(DependencyClassification.Used, declaration.Classification);
        Assert.Contains(declaration.Reasons, reason => reason.Code == DependencyClassificationReasonCode.OuterBuildImportObserved);
        Assert.All(declaration.Contexts, item => Assert.Equal("Debug", item.Context.Configuration));

        string props = Path.Combine(project.DirectoryPath, "obj", "Consumer.csproj.nuget.g.props");
        await File.WriteAllTextAsync(props, "<Project/>", ct);
        var stale = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        Assert.Equal(RemovalCoverage.Incomplete, stale.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, stale.Coverage);
        Assert.Empty(Assert.Single(stale.Projects).Classification!.Declarations);
    }

    [Fact]
    public async Task UnsupportedChildFrameworkAndChangedProjectReferenceAreRejected()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Create(workspace, "Child", "<PropertyGroup><TargetFramework>netstandard2.1</TargetFramework></PropertyGroup>");
        var root = Create(workspace, "Consumer", """
            <ItemGroup Condition="'$(Configuration)'=='Debug'">
              <ProjectReference Include="../Child/Child.csproj"/>
            </ItemGroup>
            """);
        await workspace.RestoreSuccessfullyAsync(root);
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, root.ProjectPath, Contexts: [_debug, _release]), ct: ct);
        var project = Assert.Single(result.Projects);
        Assert.Equal(ContextStatus.Unsupported, project.Outcomes[0].Status);
        Assert.True(project.Outcomes[0].Reason?.Contains("target framework or RID", StringComparison.Ordinal) == true ||
            project.Outcomes[0].Reason?.Contains("matching metadata reference", StringComparison.Ordinal) == true,
            project.Outcomes[0].Reason);
        Assert.Contains("Project references changed", project.Outcomes[1].Reason);
        Assert.Empty(project.Classification!.Declarations);
        Assert.Equal(RemovalCoverage.Incomplete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
    }

    [Fact]
    public async Task CancellationStopsBeforeNextContextAndReleasesWorkspace()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var root = Create(workspace, "Consumer");
        await workspace.RestoreSuccessfullyAsync(root);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int evaluations = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DependencyAnalysisCoordinator.AnalyzeAsync(new(workspace.RootPath, root.ProjectPath, Contexts: [_debug, _release]),
                progress =>
                {
                    if (progress.Stage == AnalysisProgressStage.ProjectEvaluated)
                    {
                        evaluations++;
                    }
                    if (progress.Stage == AnalysisProgressStage.UsageAnalyzed)
                    {
                        source.Cancel();
                    }
                }, source.Token));
        Assert.Equal(1, evaluations);
        using var stream = File.Open(root.AssetsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(stream.Length > 0);
    }

    [Fact]
    public async Task DesignTimeChangesCannotSupplyUsageOrAbsence()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Pack(workspace);
        var project = Create(workspace, "Consumer", """
            <PropertyGroup><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
            <ItemGroup><PackageReference Include="Probe" Version="1.0.0"/></ItemGroup>
            <Target Name="Change" BeforeTargets="CoreCompile" Condition="'$(DesignTimeBuild)'=='true'">
              <PropertyGroup>
                <DefineConstants Condition="'$(Configuration)'=='Future'">$(DefineConstants);NET99_0</DefineConstants>
                <DefineConstants Condition="'$(Configuration)'=='Greater'">$(DefineConstants);NET99_0_OR_GREATER</DefineConstants>
                <DefineConstants Condition="'$(Configuration)'=='Platform'">$(DefineConstants);WINDOWS99_0</DefineConstants>
                <DefineConstants Condition="'$(Configuration)'=='Missing'">TRACE</DefineConstants>
                <AllowUnsafeBlocks Condition="'$(Configuration)'=='Options'">true</AllowUnsafeBlocks>
                <Extra Condition="'$(Configuration)'=='Assembly'">Unexpected.AssemblyInfo.cs</Extra>
                <Extra Condition="'$(Configuration)'=='Global'">Unexpected.GlobalUsings.g.cs</Extra>
              </PropertyGroup>
              <Copy Condition="'$(Extra)'!=''" SourceFiles="Extra.src" DestinationFiles="$(IntermediateOutputPath)$(Extra)"/>
              <ItemGroup Condition="'$(Extra)'!=''"><Compile Include="$(IntermediateOutputPath)$(Extra)"/></ItemGroup>
              <WriteLinesToFile Condition="'$(Configuration)'=='Content'" File="$(GeneratedAssemblyInfoFile)"
                Lines="public class Added { public Probe.Marker Value%3B }" Overwrite="true"/>
            </Target>
            """);
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, "Extra.src"),
            "public class Extra { public Probe.Marker Value; }", ct);
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, "Usage.cs"),
            "#if (FUTURE && !NET99_0) || NET99_0_OR_GREATER || WINDOWS99_0\npublic class Usage { public Probe.Marker Value; }\n#endif", ct);
        await workspace.RestoreSuccessfullyAsync(project);
        foreach (string configuration in new[] { "Future", "Greater" })
        {
            var build = await DotnetCommand.RunAsync(workspace.RootPath,
                ["build", project.ProjectPath, "--no-restore", "-c", configuration, "-p:UseSharedCompilation=false"],
                workspace.EnvironmentVariables, ct);
            build.EnsureSuccess();
            using var stream = File.OpenRead(Path.Combine(project.DirectoryPath, "bin", configuration, "net10.0", "Consumer.dll"));
            using PEReader pe = new(stream);
            var reader = pe.GetMetadataReader();
            Assert.Equal(configuration == "Future", reader.AssemblyReferences.Any(reference =>
                reader.GetString(reader.GetAssemblyReference(reference).Name) == "Probe"));
        }
        string[] names = ["Debug", "Future", "Greater", "Platform", "Missing", "Options", "Assembly", "Global", "Content"];
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(new(workspace.RootPath, project.ProjectPath,
            Contexts: [.. names.Select(name => new BuildContext(name, "AnyCPU"))]), ct: ct);
        var analysis = Assert.Single(result.Projects);
        Assert.True(analysis.Outcomes[0].Status == ContextStatus.Satisfied, analysis.Outcomes[0].Reason);
        for (int i = 1; i < names.Length; i++)
        {
            var outcome = analysis.Outcomes[i];
            Assert.True(outcome.Status == ContextStatus.Unsupported, outcome.Reason);
            Assert.Contains(i switch
            {
                <= 4 => "definitions differ",
                5 => "Compiler options differ",
                8 => "source content differs",
                _ => "Unverified compilation input"
            }, outcome.Reason);
        }
        Assert.Equal(RemovalCoverage.Incomplete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
        var declaration = Assert.Single(analysis.Classification!.Declarations);
        Assert.Equal(DependencyClassification.PossiblyUnused, declaration.Classification);
        Assert.Equal("Debug", Assert.Single(declaration.Contexts).Context.Configuration);
        var rejected = await DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", project.ProjectPath, "--context", "Future|AnyCPU",
                "--context", "Assembly|AnyCPU", "-v"], workspace.EnvironmentVariables, ct);
        Assert.Equal(3, rejected.ExitCode);
        Assert.Contains("definitions differ", rejected.StandardOutput);
        Assert.Contains("Unverified compilation input", rejected.StandardOutput);
        Assert.DoesNotContain("Used Probe", rejected.StandardOutput);
    }

    [Fact]
    public async Task SolutionAndStandaloneUseTheirOwnInputsAndAliasesShareOneObservation()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Pack(workspace);
        var project = Create(workspace, "Consumer", """
            <ItemGroup><PackageReference Include="Probe" Version="1.0.0"/></ItemGroup>
            <Import Project="$(SolutionDir)Extra.props" Condition="'$(BuildingSolutionFile)'=='true'"/>
            """);
        await File.WriteAllTextAsync(Path.Combine(workspace.RootPath, "Extra.props"),
            """<Project><ItemGroup><Compile Include="Extra.src"/></ItemGroup></Project>""", ct);
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, "Extra.src"),
            "public class Extra { public Probe.Marker Value; }", ct);
        string solution = Path.Combine(workspace.RootPath, "App.slnx");
        await File.WriteAllTextAsync(solution, """<Solution><Project Path="Consumer/Consumer.csproj"/></Solution>""", ct);
        await workspace.RestoreSuccessfullyAsync(project);
        var local = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, project.ProjectPath, Contexts: [_debug]), ct: ct);
        Assert.Equal(RemovalCoverage.Complete, local.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, local.Coverage);
        Assert.Equal(DependencyClassification.PossiblyUnused, Assert.Single(Assert.Single(local.Projects).Classification!.Declarations).Classification);
        int evaluations = 0;
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new(workspace.RootPath, SolutionPath: solution, Contexts: [_debug, new("debug", "Any CPU"), _debug]),
            progress => evaluations += progress.Stage == AnalysisProgressStage.ProjectEvaluated ? 1 : 0, ct);
        var analysis = Assert.Single(result.Projects);
        Assert.Equal(2, analysis.Outcomes.Count);
        Assert.All(analysis.Outcomes, item => Assert.True(item.Status == ContextStatus.Satisfied, item.Reason));
        Assert.Equal(RemovalCoverage.Complete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
        Assert.Equal(1, evaluations);
        var declaration = Assert.Single(analysis.Classification!.Declarations);
        Assert.Equal(DependencyClassification.Used, declaration.Classification);
        Assert.Single(declaration.Contexts);

        string[] command = [typeof(TidyCommand).Assembly.Location, "--solution", solution, "--check"];
        var aliases = await DotnetCommand.RunAsync(workspace.RootPath,
            [.. command, "--context", "Debug|AnyCPU", "--context", "debug|Any CPU"], workspace.EnvironmentVariables, ct);
        Assert.Equal(0, aliases.ExitCode);
        Assert.Contains("Structural coverage: Complete (requested contexts only)", aliases.StandardOutput);
        Assert.Contains("Removal coverage: Incomplete", aliases.StandardOutput);

        var mixed = await DotnetCommand.RunAsync(workspace.RootPath,
            [.. command, "--context", "Debug|AnyCPU", "--context", "Absent|x64"], workspace.EnvironmentVariables, ct);
        Assert.Equal(3, mixed.ExitCode);
        Assert.Contains("Debug|AnyCPU: Satisfied", mixed.StandardOutput);
        Assert.Contains("Absent|x64 -> unmapped: Missing", mixed.StandardOutput);
        Assert.Contains("Structural coverage: Incomplete", mixed.StandardOutput);
        Assert.Contains("Analysis incomplete", mixed.StandardOutput);
        Assert.DoesNotContain("Analysis complete", mixed.StandardOutput);
    }

    [Fact]
    public async Task ChangedGeneratedImportsCannotReuseCompatibleAssets()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        ClassificationTestProjects.PackTool(workspace, "Direct", "build/Direct.targets");
        ClassificationTestProjects.PackTool(workspace, "Flow", "buildTransitive/Flow.props");
        var project = Create(workspace, "Consumer", """
            <ItemGroup>
              <PackageReference Include="Direct" Version="1.0.0"/>
              <PackageReference Include="Flow" Version="1.0.0"/>
            </ItemGroup>
            """);
        await workspace.RestoreSuccessfullyAsync(project);
        var request = new DependencyAnalysisRequest(workspace.RootPath, project.ProjectPath, Contexts: [_debug]);
        var control = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        var positive = Assert.Single(Assert.Single(control.Projects).Outcomes);
        Assert.True(positive.Status == ContextStatus.Satisfied, positive.Reason);
        var assets = await File.ReadAllBytesAsync(project.AssetsFilePath, ct);
        string prefix = Path.Combine(project.DirectoryPath, "obj", "Consumer.csproj.nuget.g.");
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, "More.src"), "public class More {}", ct);
        foreach (var (extension, change) in new[]
        {
            ("targets", """<ItemGroup><Compile Include="More.src"/></ItemGroup>"""),
            ("props", "<PropertyGroup><DefineConstants>BAD</DefineConstants></PropertyGroup>"),
            ("props", """<ItemGroup Condition="'$(Configuration)'=='Release'"><Compile Include="More.src"/></ItemGroup>"""),
            ("targets", """<Import Project="other.targets" Condition="Exists('other.targets')"/>"""),
            ("props", ""),
            ("targets", "")
        })
        {
            string file = prefix + extension;
            string original = await File.ReadAllTextAsync(file, ct);
            if (change.Length == 0)
            {
                File.Delete(file);
            }
            else
            {
                await File.WriteAllTextAsync(file, original.Replace("</Project>", change + "</Project>", StringComparison.Ordinal), ct);
            }
            var result = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
            var analysis = Assert.Single(result.Projects);
            var outcome = Assert.Single(analysis.Outcomes);
            Assert.Equal(change.Length == 0 ? ContextStatus.Missing : ContextStatus.Failed, outcome.Status);
            Assert.Contains(change.Length == 0 ? extension : "generated NuGet import", outcome.Reason);
            Assert.Equal(RemovalCoverage.Incomplete, result.StructuralCoverage);
            Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
            Assert.Empty(analysis.Classification!.Declarations);
            Assert.Equal(assets, await File.ReadAllBytesAsync(project.AssetsFilePath, ct));
            await File.WriteAllTextAsync(file, original, ct);
        }
    }

    [Fact]
    public async Task NestedReferencesAndRestoreWindowIncludeEveryIncomingEdge()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        var domain = Create(workspace, "Domain");
        Create(workspace, "Application", """
            <ItemGroup><ProjectReference Include="../Domain/Domain.csproj">
              <AdditionalProperties Condition="'$(Configuration)'=='Release'">Configuration=Debug</AdditionalProperties>
            </ProjectReference></ItemGroup>
            <Target Name="Fail" BeforeTargets="CoreCompile" Condition="'$(DesignTimeBuild)'=='true' And '$(Configuration)'=='Broken'">
              <Error Text="Missing nested input"/>
            </Target>
            """);
        Create(workspace, "Library", """<ItemGroup><ProjectReference Include="../Domain/Domain.csproj"/></ItemGroup>""");
        var root = Create(workspace, "Api", """
            <ItemGroup>
              <ProjectReference Include="../Application/Application.csproj"/>
              <ProjectReference Include="../Library/Library.csproj"/>
            </ItemGroup>
            """);
        await workspace.RestoreSuccessfullyAsync(root);
        var request = new DependencyAnalysisRequest(workspace.RootPath, root.ProjectPath, Contexts: [_debug]);
        var control = await DependencyAnalysisCoordinator.AnalyzeAsync(request with
        {
            Contexts = [_debug, _release, new("Broken", "AnyCPU")]
        }, ct: ct);
        var outcomes = Assert.Single(control.Projects).Outcomes;
        Assert.True(outcomes[0].Status == ContextStatus.Satisfied, outcomes[0].Reason);
        Assert.Equal(ContextStatus.Unsupported, outcomes[1].Status);
        Assert.Contains("AdditionalProperties", outcomes[1].Reason);
        Assert.Equal(ContextStatus.Unsupported, outcomes[2].Status);
        Assert.Contains("Missing nested input", outcomes[2].Reason);
        Assert.Equal(RemovalCoverage.Incomplete, control.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, control.Coverage);
        foreach (var stage in new[] { AnalysisProgressStage.ArtifactsCaptured, AnalysisProgressStage.ProjectEvaluated,
                     AnalysisProgressStage.WorkspaceLoaded, AnalysisProgressStage.UsageAnalyzed })
        {
            string file = stage == AnalysisProgressStage.WorkspaceLoaded ? domain.AssetsFilePath :
                Path.Combine(root.DirectoryPath, "obj", "Api.csproj.nuget.g.targets");
            var result = await DependencyAnalysisCoordinator.AnalyzeAsync(request, progress =>
            {
                if (progress.Stage == stage)
                {
                    File.AppendAllText(file, " ");
                }
            }, ct);
            var analysis = Assert.Single(result.Projects);
            var outcome = Assert.Single(analysis.Outcomes);
            Assert.Equal(ContextStatus.Failed, outcome.Status);
            Assert.Contains("changed during analysis", outcome.Reason);
            Assert.Equal(RemovalCoverage.Incomplete, result.StructuralCoverage);
            Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
            Assert.Empty(analysis.Classification!.Declarations);
        }
    }

    [Fact]
    public async Task VerifiedConfigurationsKeepOuterParticipationSeparateFromInnerUsage()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        ClassificationTestProjects.PackTool(workspace, "Outer", "buildMultiTargeting/Outer.props");
        var project = Create(workspace, "Consumer", """
            <PropertyGroup Condition="'$(Configuration)'=='Debug'">
              <TargetFramework/><TargetFrameworks>net10.0;netstandard2.1</TargetFrameworks>
            </PropertyGroup>
            <ItemGroup><PackageReference Include="Outer" Version="1.0.0"/></ItemGroup>
            """);
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, "Directory.Build.props"), """
            <Project><PropertyGroup><BaseIntermediateOutputPath>obj/$(Configuration)/</BaseIntermediateOutputPath>
            <DefaultItemExcludes>obj/**</DefaultItemExcludes></PropertyGroup></Project>
            """, ct);
        foreach (var context in new[] { _debug, _release })
        {
            var restore = await DotnetCommand.RunAsync(workspace.RootPath,
                ["restore", project.ProjectPath, "--configfile", workspace.NuGetConfigPath, "--packages",
                    workspace.PackageCachePath, $"-p:Configuration={context.Configuration}"], workspace.EnvironmentVariables, ct);
            restore.EnsureSuccess();
        }
        var request = new DependencyAnalysisRequest(workspace.RootPath, project.ProjectPath, Contexts: [_debug, _release]);
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        var analysis = Assert.Single(result.Projects);
        Assert.All(analysis.Outcomes, item => Assert.True(item.Status == ContextStatus.Satisfied, item.Reason));
        Assert.Equal(RemovalCoverage.Complete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
        var declaration = Assert.Single(analysis.Classification!.Declarations);
        Assert.Equal(DependencyClassification.Used, declaration.Classification);
        var outer = Assert.Single(declaration.Reasons, reason => reason.Code == DependencyClassificationReasonCode.OuterBuildImportObserved);
        Assert.Equal(_debug, outer.Origin!.Requested);
        Assert.Equal(_debug, outer.Origin.Effective);
        Assert.All(declaration.Contexts, item => Assert.NotEqual(DependencyClassification.Used, item.Classification));
        var cli = await DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", project.ProjectPath,
                "--context", "Debug|AnyCPU", "--context", "Release|AnyCPU", "-v"], workspace.EnvironmentVariables, ct);
        Assert.Equal(0, cli.ExitCode);
        Assert.Contains("Structural coverage: Complete", cli.StandardOutput);
        Assert.Contains("Removal coverage: Incomplete", cli.StandardOutput);
        Assert.Contains("Removal is not authorized", cli.StandardOutput);
        Assert.Contains("Independent compiler authority is unavailable", cli.StandardOutput);
        Assert.Contains("Outer build Debug|AnyCPU -> Debug|AnyCPU", cli.StandardOutput);
        Assert.DoesNotContain("Outer build Release", cli.StandardOutput);

        var changed = await DependencyAnalysisCoordinator.AnalyzeAsync(request with
        {
            Contexts = [_debug]
        }, progress =>
        {
            if (progress.Stage == AnalysisProgressStage.ProjectEvaluated)
            {
                File.AppendAllText(Path.Combine(workspace.PackageCachePath, "outer", "1.0.0", "buildMultiTargeting", "Outer.props"), " ");
            }
        }, ct);
        var invalid = Assert.Single(changed.Projects);
        Assert.Contains("changed during analysis", Assert.Single(invalid.Outcomes).Reason);
        Assert.Equal(RemovalCoverage.Incomplete, changed.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, changed.Coverage);
        Assert.Empty(invalid.Classification!.Declarations);
    }

    [Fact]
    public async Task SolutionConditionalDeclarationsRequireMatchingRestoreAndMapping()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Pack(workspace);
        var leaf = Create(workspace, "Leaf");
        await workspace.RestoreSuccessfullyAsync(leaf);
        var project = Create(workspace, "Consumer", """
            <ItemGroup Condition="'$(BuildingSolutionFile)'=='true'">
              <PackageReference Include="Probe" Version="1.0.0"/>
              <ProjectReference Include="../Leaf/Leaf.csproj"/>
              <Compile Include="Extra.src"/>
            </ItemGroup>
            """);
        await File.WriteAllTextAsync(Path.Combine(project.DirectoryPath, "Extra.src"),
            "public class Extra { public Probe.Marker Value; public Leaf Child; }", ct);
        string solution = Path.Combine(workspace.RootPath, "App.slnx");
        await File.WriteAllTextAsync(solution, """
            <Solution><Project Path="Leaf/Leaf.csproj"/><Project Path="Consumer/Consumer.csproj"/></Solution>
            """, ct);
        var request = new DependencyAnalysisRequest(workspace.RootPath, SolutionPath: solution, Contexts: [_debug]);
        await workspace.RestoreSuccessfullyAsync(project);
        var stale = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        var rejected = Assert.Single(stale.Projects, item => item.ProjectPath == project.ProjectPath);
        Assert.Equal(ContextStatus.Failed, Assert.Single(rejected.Outcomes).Status);
        Assert.Contains("references changed", rejected.Outcomes[0].Reason);
        Assert.Empty(rejected.Classification!.Declarations);
        Assert.Equal(RemovalCoverage.Incomplete, stale.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, stale.Coverage);

        var restore = await DotnetCommand.RunAsync(workspace.RootPath,
            ["restore", project.ProjectPath, "--configfile", workspace.NuGetConfigPath, "--packages",
                workspace.PackageCachePath, "-p:BuildingSolutionFile=true"], workspace.EnvironmentVariables, ct);
        restore.EnsureSuccess();
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        var verified = Assert.Single(result.Projects, item => item.ProjectPath == project.ProjectPath);
        var outcome = Assert.Single(verified.Outcomes);
        Assert.True(outcome.Status == ContextStatus.Satisfied, outcome.Reason);
        Assert.Equal(RemovalCoverage.Complete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
        Assert.Equal(2, verified.Classification!.Declarations.Count);
        Assert.All(verified.Classification.Declarations, declaration => Assert.Equal(DependencyClassification.Used, declaration.Classification));
    }

    [Fact]
    public async Task ReferenceMetadataAndGeneratorOutputsAreNotOrdinarySourceEvidence()
    {
        using TemporaryDotnetWorkspace workspace = new();
        var ct = TestContext.Current.CancellationToken;
        Create(workspace, "Child");
        var root = Create(workspace, "Consumer", """
            <ItemGroup>
              <ProjectReference Include="../Child/Child.csproj">
                <Aliases Condition="'$(Configuration)'=='Alias'">Only</Aliases>
                <EmbedInteropTypes Condition="'$(Configuration)'=='Embed'">true</EmbedInteropTypes>
              </ProjectReference>
              <Analyzer Include="../Generator.dll" Condition="'$(Configuration)'=='Generator'"/>
            </ItemGroup>
            <Target Name="DuplicateReference" BeforeTargets="CoreCompile" Condition="'$(Configuration)'=='Duplicate'">
              <ItemGroup><ReferencePathWithRefAssemblies Include="@(ReferencePathWithRefAssemblies)"/></ItemGroup>
            </Target>
            """);
        await File.WriteAllBytesAsync(Path.Combine(workspace.RootPath, "Generator.dll"),
            TestAssemblyCompiler.Compile("Generator", ["""
                using Microsoft.CodeAnalysis;
                [Generator] public sealed class AddUsage : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context) =>
                        context.RegisterPostInitializationOutput(c => c.AddSource("Use.g.cs", "public class Use { public Child Value; }"));
                }
                """]), ct);
        await workspace.RestoreSuccessfullyAsync(root);
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(new(workspace.RootPath, root.ProjectPath,
            Contexts: [_debug, new("Alias", "AnyCPU"), new("Embed", "AnyCPU"), new("Duplicate", "AnyCPU")]), ct: ct);
        var analysis = Assert.Single(result.Projects);
        Assert.True(analysis.Outcomes[0].Status == ContextStatus.Satisfied, analysis.Outcomes[0].Reason);
        Assert.Contains("Aliases", analysis.Outcomes[1].Reason);
        Assert.Contains("EmbedInteropTypes", analysis.Outcomes[2].Reason);
        Assert.Contains("duplicate references", analysis.Outcomes[3].Reason);
        Assert.All(analysis.Outcomes.Skip(1), item => Assert.Equal(ContextStatus.Unsupported, item.Status));
        Assert.Equal(RemovalCoverage.Incomplete, result.StructuralCoverage);
        Assert.Equal(RemovalCoverage.Incomplete, result.Coverage);
        Assert.Equal(DependencyClassification.PossiblyUnused, Assert.Single(analysis.Classification!.Declarations).Classification);
        // Keep the generator assembly mapped only in the short-lived CLI process on Windows.
        var generated = await DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", root.ProjectPath, "--context", "Generator|AnyCPU", "-v"],
            workspace.EnvironmentVariables, ct);
        Assert.Equal(3, generated.ExitCode);
        Assert.Contains("Structural coverage: Incomplete", generated.StandardOutput);
        Assert.Contains("Unsupported", generated.StandardOutput);
        Assert.Contains("Unverified compilation input", generated.StandardOutput);
        Assert.Contains("Use.g.cs", generated.StandardOutput);
        Assert.Contains("Removal coverage: Incomplete", generated.StandardOutput);
    }
}

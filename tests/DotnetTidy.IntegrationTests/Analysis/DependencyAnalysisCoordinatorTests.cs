using System.Text.Json.Nodes;
using System.Xml.Linq;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.IntegrationTests.Infrastructure;

namespace DotnetTidy.IntegrationTests.Analysis;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class DependencyAnalysisCoordinatorTests
{
    [Fact]
    public async Task AnalyzeAsync_WithMissingAssets_ReportsRestoreRequiredAndRecoversAfterRestore()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject project = CreateProject(workspace, "Unrestored", "namespace Unrestored; internal sealed class Value { }");

        DependencyAnalysisResult missing = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new DependencyAnalysisRequest(workspace.RootPath, ProjectPath: project.ProjectPath),
            progress: null, TestContext.Current.CancellationToken);

        ProjectAnalysisResult affected = Assert.Single(missing.Projects);
        Assert.Equal(AnalysisCompletion.Incomplete, affected.Completion);
        Assert.Contains(affected.Diagnostics, diagnostic =>
            diagnostic.Id == "DTA5004" &&
            diagnostic.Message.Contains("dotnet restore", StringComparison.Ordinal));

        await RestoreAsync(workspace, project);
        DependencyAnalysisResult restored = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new DependencyAnalysisRequest(workspace.RootPath, ProjectPath: project.ProjectPath),
            progress: null, TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisCompletion.Complete, Assert.Single(restored.Projects).Completion);
        Assert.DoesNotContain(restored.Projects.SelectMany(item => item.Diagnostics),
            diagnostic => diagnostic.Id == "DTA5004");
    }

    [Fact]
    public async Task AnalyzeAsync_AfterRestoreDoesNotRequireConsumerBuildOrChangeAfterBuild()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string ReferencedProjectName = "RestoreOnlyLibrary";

        TemporaryProject referencedProject = TemporaryProject.Create(
            workspace.RootPath,
            ReferencedProjectName,
            new XDocument(
                new XElement(
                    "Project",
                    new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                    new XElement(
                        "PropertyGroup",
                        new XElement("TargetFramework", "net10.0"),
                        new XElement("NuGetAudit", "false")))),
            new Dictionary<string, string>
            {
                ["Marker.cs"] =
                    "namespace RestoreOnlyLibrary; public sealed class Marker { }"
            });

        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "RestoreOnlyConsumer",
            new XDocument(
                new XElement(
                    "Project",
                    new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                    new XElement(
                        "PropertyGroup",
                        new XElement("TargetFramework", "net10.0"),
                        new XElement("NuGetAudit", "false")),
                    new XElement(
                        "ItemGroup",
                        new XElement(
                            "ProjectReference",
                            new XAttribute("Include", referencedProject.ProjectPath))))),
            new Dictionary<string, string>
            {
                ["RestoreOnlyConsumer.cs"] =
                    "namespace RestoreOnlyConsumer; internal sealed class Value { private readonly RestoreOnlyLibrary.Marker _marker = new(); }"
            });

        await RestoreAsync(workspace, consumer);
        Assert.False(Directory.Exists(Path.Combine(referencedProject.DirectoryPath, "bin")));
        Assert.False(Directory.Exists(Path.Combine(consumer.DirectoryPath, "bin")));

        DependencyAnalysisResult beforeBuild =
            await DependencyAnalysisCoordinator.AnalyzeAsync(
                new DependencyAnalysisRequest(
                    workspace.RootPath,
                    ProjectPath: consumer.ProjectPath),
                progress: null,
                TestContext.Current.CancellationToken);

        ProjectAnalysisResult projectResult = Assert.Single(beforeBuild.Projects);
        Assert.Equal(AnalysisCompletion.Complete, projectResult.Completion);
        ProjectDependencyClassificationAnalysis classification = Assert.IsType<
            ProjectDependencyClassificationAnalysis>(projectResult.Classification);
        Assert.Equal(
            DependencyClassification.Used,
            Assert.Single(classification.Declarations,
                declaration => declaration.Id == referencedProject.ProjectPath).Classification);

        DotnetCommandResult build = await workspace.BuildAsync(
            consumer, TestContext.Current.CancellationToken);
        build.EnsureSuccess();

        DependencyAnalysisResult afterBuild =
            await DependencyAnalysisCoordinator.AnalyzeAsync(
                new DependencyAnalysisRequest(
                    workspace.RootPath,
                    ProjectPath: consumer.ProjectPath),
                progress: null,
                TestContext.Current.CancellationToken);

        ProjectAnalysisResult rebuiltProject = Assert.Single(afterBuild.Projects);
        Assert.Equal(AnalysisCompletion.Complete, rebuiltProject.Completion);
        ProjectDependencyClassificationAnalysis rebuiltClassification = Assert.IsType<
            ProjectDependencyClassificationAnalysis>(rebuiltProject.Classification);
        Assert.Equal(
            classification.Declarations.Select(declaration =>
                (declaration.Id, declaration.Classification)),
            rebuiltClassification.Declarations.Select(declaration =>
                (declaration.Id, declaration.Classification)));
    }

    [Fact]
    public async Task AnalyzeAsync_WithMixedRestoreState_PreservesCompleteProject()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject restored = CreateProject(workspace, "Restored", "namespace Restored; internal sealed class Value { }");
        TemporaryProject unrestored = CreateProject(workspace, "Unrestored", "namespace Unrestored; internal sealed class Value { }");
        await RestoreAsync(workspace, restored);
        string solutionPath = Path.Combine(workspace.RootPath, "MixedRestore.slnx");
        WriteSolution(solutionPath, restored.ProjectPath, unrestored.ProjectPath);

        DependencyAnalysisResult result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new DependencyAnalysisRequest(workspace.RootPath, SolutionPath: solutionPath),
            progress: null, TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisCompletion.Incomplete, result.Completion);
        Assert.Equal(AnalysisCompletion.Complete,
            Assert.Single(result.Projects, item => item.ProjectPath == restored.ProjectPath).Completion);
        ProjectAnalysisResult affected = Assert.Single(result.Projects,
            item => item.ProjectPath == unrestored.ProjectPath);
        Assert.Equal(AnalysisCompletion.Incomplete, affected.Completion);
        Assert.Contains(affected.Diagnostics, diagnostic => diagnostic.Id == "DTA5004");
    }

    [Fact]
    public async Task CommandLine_WithAllProjectsUnrestored_ReportsRestoreAndSucceedsAfterRestore()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject first = CreateProject(workspace, "FirstUnrestored", "namespace FirstUnrestored; internal sealed class Value { }");
        TemporaryProject second = CreateProject(workspace, "SecondUnrestored", "namespace SecondUnrestored; internal sealed class Value { }");
        string solutionPath = Path.Combine(workspace.RootPath, "Unrestored.slnx");
        WriteSolution(solutionPath, first.ProjectPath, second.ProjectPath);

        DotnetCommandResult missing = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath, "--check"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
        DotnetCommandResult verbose = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath, "--verbose"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);

        Assert.Equal(3, missing.ExitCode);
        Assert.Contains("missing for all 2 projects", missing.StandardOutput);
        Assert.Contains("0/2 projects complete", missing.StandardOutput);
        Assert.DoesNotContain("DTA5004", missing.StandardOutput);
        Assert.DoesNotContain("\u001b[", missing.StandardOutput);
        Assert.Contains("DTA5004", verbose.StandardOutput);
        Assert.Equal(3, verbose.ExitCode);

        await RestoreAsync(workspace, first);
        await RestoreAsync(workspace, second);
        DotnetCommandResult restored = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath, "--check"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);

        Assert.Equal(0, restored.ExitCode);
        Assert.Contains("Analysis complete", restored.StandardOutput);
    }

    [Fact]
    public async Task AnalyzeAsync_WithInvalidAssets_DoesNotReportMissingAssets()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject project = CreateProject(workspace, "InvalidAssets", "namespace InvalidAssets; internal sealed class Value { }");
        Directory.CreateDirectory(Path.GetDirectoryName(project.AssetsFilePath)!);
        await File.WriteAllTextAsync(project.AssetsFilePath, "not valid json",
            TestContext.Current.CancellationToken);

        DependencyAnalysisResult result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new DependencyAnalysisRequest(workspace.RootPath, ProjectPath: project.ProjectPath),
            progress: null, TestContext.Current.CancellationToken);

        ProjectAnalysisResult affected = Assert.Single(result.Projects);
        Assert.Equal(AnalysisCompletion.Incomplete, affected.Completion);
        Assert.Contains(affected.Diagnostics, diagnostic => diagnostic.Id == "DTA5002");
        Assert.DoesNotContain(affected.Diagnostics, diagnostic => diagnostic.Id == "DTA5004");
    }

    [Fact]
    public async Task AnalyzeAsync_WithIncompleteResolvedPackageInventory_ReportsDta5002()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string PackageId = "DotnetTidy.Integration.CorruptTarget";
        const string ParentId = "DotnetTidy.Integration.CorruptParent";
        TemporaryProject package = TemporaryProject.CreatePackageProject(
            workspace.RootPath, PackageId, "1.0.0");
        await workspace.CreatePackageAsync(package,
            TestContext.Current.CancellationToken);
        XDocument parentDocument = new(
            new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup",
                    new XElement("TargetFramework", "net10.0"),
                    new XElement("PackageId", ParentId),
                    new XElement("PackageVersion", "1.0.0"),
                    new XElement("Authors", "DotnetTidy"),
                    new XElement("Description", "Corrupt graph fixture."),
                    new XElement("NuGetAudit", "false")),
                new XElement("ItemGroup",
                    new XElement("PackageReference",
                        new XAttribute("Include", PackageId),
                        new XAttribute("Version", "1.0.0")))));
        TemporaryProject parent = TemporaryProject.Create(
            workspace.RootPath, "CorruptParent", parentDocument,
            new Dictionary<string, string>
            {
                ["Marker.cs"] = "namespace CorruptParent; public sealed class Marker { }"
            });
        await workspace.CreatePackageAsync(parent,
            TestContext.Current.CancellationToken);
        TemporaryProject consumer = TemporaryProject.CreateConsumerProject(
            workspace.RootPath, ParentId, "1.0.0");
        await RestoreAsync(workspace, consumer);

        JsonNode assets = JsonNode.Parse(
            await File.ReadAllTextAsync(consumer.AssetsFilePath,
                TestContext.Current.CancellationToken))!;
        JsonObject target = (JsonObject)assets["targets"]!["net10.0"]!;
        Assert.True(target.Remove($"{PackageId}/1.0.0"));
        await File.WriteAllTextAsync(consumer.AssetsFilePath,
            assets.ToJsonString(), TestContext.Current.CancellationToken);

        DependencyAnalysisResult result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new DependencyAnalysisRequest(workspace.RootPath,
                ProjectPath: consumer.ProjectPath),
            progress: null, TestContext.Current.CancellationToken);

        ProjectAnalysisResult projectResult = Assert.Single(result.Projects);
        Assert.Equal(AnalysisCompletion.Incomplete, projectResult.Completion);
        Assert.Contains(projectResult.Diagnostics, diagnostic =>
            diagnostic.Id == "DTA5002");
        ProjectDependencyClassificationAnalysis classification = Assert.IsType<
            ProjectDependencyClassificationAnalysis>(projectResult.Classification);
        Assert.DoesNotContain(classification.Declarations,
            declaration => declaration.Classification ==
                DependencyClassification.SafeToRemove);
    }
    [Fact]
    public async Task AnalyzeAsync_WithPartialSolution_PreservesSuccessfulProject()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject valid = CreateProject(
            workspace,
            "Valid",
            "namespace Valid; internal sealed class Value { }");
        await RestoreAsync(workspace, valid);

        string missingPath = Path.Combine(
            workspace.RootPath,
            "Missing",
            "Missing.csproj");
        string unsupportedPath = Path.Combine(
            workspace.RootPath,
            "VisualBasic",
            "VisualBasic.vbproj");
        string solutionPath = Path.Combine(workspace.RootPath, "Mixed.slnx");
        WriteSolution(
            solutionPath,
            valid.ProjectPath,
            missingPath,
            unsupportedPath);

        DependencyAnalysisResult result =
            await DependencyAnalysisCoordinator.AnalyzeAsync(
                new DependencyAnalysisRequest(
                    workspace.RootPath,
                    SolutionPath: solutionPath),
                progress: null,
                TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisCompletion.Incomplete, result.Completion);
        Assert.Equal(3, result.Projects.Count);
        Assert.Equal(
            AnalysisCompletion.Complete,
            Assert.Single(result.Projects, project =>
                project.ProjectPath == valid.ProjectPath).Completion);
        Assert.Equal(
            AnalysisCompletion.Failed,
            Assert.Single(result.Projects, project =>
                project.ProjectPath == missingPath).Completion);
        ProjectAnalysisResult unsupported = Assert.Single(
            result.Projects,
            project => project.ProjectPath == unsupportedPath);
        Assert.False(unsupported.IsSupported);
        Assert.Equal(AnalysisCompletion.Failed, unsupported.Completion);
    }

    [Fact]
    public async Task AnalyzeAsync_WithExternalProjectReference_UsesEvidenceWithoutAddingTopLevelProject()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject external = CreateProject(
            workspace,
            "External",
            "namespace External; public sealed class Marker { }");
        XDocument consumerDocument = CreateProjectDocument();
        consumerDocument.Root!.Add(new XElement(
            "ItemGroup",
            new XElement(
                "ProjectReference",
                new XAttribute("Include", external.ProjectPath))));
        TemporaryProject consumer = TemporaryProject.Create(
            workspace.RootPath,
            "Consumer",
            consumerDocument,
            new Dictionary<string, string>
            {
                ["Consumer.cs"] =
                    "namespace Consumer; internal sealed class Value { private readonly External.Marker _marker = new(); }"
            });
        await RestoreAsync(workspace, consumer);

        string solutionPath = Path.Combine(workspace.RootPath, "Consumer.slnx");
        WriteSolution(solutionPath, consumer.ProjectPath);

        DependencyAnalysisResult result =
            await DependencyAnalysisCoordinator.AnalyzeAsync(
                new DependencyAnalysisRequest(
                    workspace.RootPath,
                    SolutionPath: solutionPath),
                progress: null,
                TestContext.Current.CancellationToken);

        ProjectAnalysisResult project = Assert.Single(result.Projects);
        Assert.Equal(consumer.ProjectPath, project.ProjectPath);
        Assert.Equal(AnalysisCompletion.Complete, project.Completion);
        DependencyDeclarationClassification reference = Assert.Single(
            project.Classification!.Declarations,
            declaration => declaration.Identity.Type == DependencyType.Project);
        Assert.Equal(DependencyClassification.Used, reference.Classification);
        Assert.DoesNotContain(result.Projects, item =>
            item.ProjectPath == external.ProjectPath);
    }

    [Fact]
    public async Task AnalyzeAsync_DoesNotModifyProtectedDependencyFiles()
    {
        using TemporaryDotnetWorkspace workspace = new();
        string centralPath = Path.Combine(
            workspace.RootPath,
            "Directory.Packages.props");
        File.WriteAllText(
            centralPath,
            "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup></Project>");
        XDocument projectDocument = CreateProjectDocument();
        projectDocument.Root!.Element("PropertyGroup")!.Add(
            new XElement("RestorePackagesWithLockFile", "true"));
        TemporaryProject project = TemporaryProject.Create(
            workspace.RootPath,
            "Protected",
            projectDocument,
            new Dictionary<string, string>
            {
                ["Value.cs"] = "namespace Protected; internal sealed class Value { }"
            });
        await RestoreAsync(workspace, project);
        string lockPath = Path.Combine(project.DirectoryPath, "packages.lock.json");
        Assert.True(File.Exists(lockPath));

        Dictionary<string, byte[]> before = new()
        {
            [project.ProjectPath] = File.ReadAllBytes(project.ProjectPath),
            [centralPath] = File.ReadAllBytes(centralPath),
            [lockPath] = File.ReadAllBytes(lockPath)
        };

        DependencyAnalysisResult result =
            await DependencyAnalysisCoordinator.AnalyzeAsync(
                new DependencyAnalysisRequest(
                    workspace.RootPath,
                    ProjectPath: project.ProjectPath),
                progress: null,
                TestContext.Current.CancellationToken);

        Assert.Equal(AnalysisCompletion.Complete, result.Completion);

        foreach ((string path, byte[] content) in before)
        {
            Assert.Equal(content, File.ReadAllBytes(path));
        }
    }

    [Fact]
    public async Task CommandLine_WithUnusedProjectReference_DisplaysPathsRelativeToInvocationDirectory()
    {
        using TemporaryDotnetWorkspace workspace = new();
        string source = Path.Combine(workspace.RootPath, "src");
        TemporaryProject domain = TemporaryProject.Create(source, "MyDomain", CreateProjectDocument());
        XDocument document = CreateProjectDocument();
        document.Root!.Add(new XElement(
            "ItemGroup",
            new XElement(
                "ProjectReference",
                new XAttribute("Include", "../MyDomain/MyDomain.csproj"))));
        TemporaryProject app = TemporaryProject.Create(source, "MyApp", document);
        const string SolutionName = "Example.slnx";
        WriteSolution(Path.Combine(source, SolutionName), app.ProjectPath, domain.ProjectPath);

        // Resolve the solution from each process's working directory even when the temp path is a symlink.
        DotnetCommandResult restore = await DotnetCommand.RunAsync(
            source,
            ["restore", SolutionName, "--configfile", workspace.NuGetConfigPath, "--packages", workspace.PackageCachePath],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
        restore.EnsureSuccess();

        DotnetCommandResult concise = await DotnetCommand.RunAsync(
            source,
            [typeof(TidyCommand).Assembly.Location, "--solution", SolutionName, "--check"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
        DotnetCommandResult verbose = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", Path.Combine("src", SolutionName), "--verbose"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);

        concise.EnsureSuccess();
        verbose.EnsureSuccess();
        string reference = Path.Combine("MyDomain", "MyDomain.csproj");
        Assert.Contains($"Possibly unused {reference}", concise.StandardOutput);
        Assert.Contains($"Possibly unused {Path.Combine("src", reference)}", verbose.StandardOutput);
        string declaration = Path.Combine("src", "MyApp", "MyApp.csproj");
        Assert.Contains($"Declared at: {declaration}:8", verbose.StandardOutput);
        Assert.Contains("MyDomain", verbose.StandardOutput.Split("Details")[0]);
        Assert.DoesNotContain("  MyDomain" + Environment.NewLine, verbose.StandardOutput.Split("Details")[1]);
    }

    [Fact]
    public async Task CommandLine_VerboseGroupsRestoredAnalyzerAndPackageResourcesDeterministically()
    {
        using TemporaryDotnetWorkspace workspace = new();
        const string PackageId = "DotnetTidy.Integration.Localized";
        TemporaryProject package = TemporaryProject.CreatePackageProject(workspace.RootPath, PackageId, "1.2.3");
        XDocument document = XDocument.Load(package.ProjectPath);
        // Use the locally built assembly for both analyzer inventory and package resource paths.
        document.Root!.Add(new XElement("ItemGroup",
            new XElement("None",
                new XAttribute("Include", "bin/Release/net10.0/PackageSource.dll"),
                new XAttribute("Pack", "true"),
                new XAttribute("PackagePath", "analyzers/dotnet/cs/PackageSource.dll;" +
                    "analyzers/dotnet/cs/fr/PackageSource.resources.dll;" +
                    "analyzers/dotnet/cs/de/PackageSource.resources.dll;" +
                    "lib/net10.0/fr/PackageSource.resources.dll;" +
                    "lib/net10.0/de/PackageSource.resources.dll"))));
        document.Save(package.ProjectPath);
        await workspace.CreatePackageAsync(package, TestContext.Current.CancellationToken);
        TemporaryProject consumer = TemporaryProject.CreateConsumerProject(workspace.RootPath, PackageId, "1.2.3");
        await RestoreAsync(workspace, consumer);

        async Task<string> RunAsync()
        {
            DotnetCommandResult result = await DotnetCommand.RunAsync(
                workspace.RootPath,
                [typeof(TidyCommand).Assembly.Location, "--project", consumer.ProjectPath, "--verbose"],
                workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
            result.EnsureSuccess();
            return result.StandardOutput;
        }

        string output = await RunAsync();
        Assert.Equal(output, await RunAsync());
        Assert.DoesNotContain('\u001b', output);
        Assert.Contains($"{PackageId} 1.2.3", output);
        Assert.Contains("Asset evidence (3)", output);
        Assert.Contains("analyzers/dotnet/cs/PackageSource.dll", output);
        Assert.Contains("Localized resources (2): analyzers/dotnet/cs/{de, fr}/PackageSource.resources.dll", output);
        Assert.Contains("ResourceAssetsPresent (Blocking)", output);
        Assert.Contains("Asset evidence (2)", output);
        Assert.Contains("Localized resources (2): lib/net10.0/{de, fr}/PackageSource.resources.dll", output);
    }

    [Fact]
    public async Task CommandLine_WithCheck_AnalyzesRestoredProjectEndToEnd()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject project = CreateProject(
            workspace,
            "CommandLine",
            "namespace CommandLine; internal sealed class Value { }");
        await RestoreAsync(workspace, project);

        DotnetCommandResult result = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [
                typeof(TidyCommand).Assembly.Location,
                "--project",
                project.ProjectPath,
                "--check"
            ],
            workspace.EnvironmentVariables,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("CommandLine.csproj - 1 project", result.StandardOutput);
        Assert.Contains("Analysis complete", result.StandardOutput);
        Assert.Contains("No dependency files modified.", result.StandardOutput);

        Dictionary<string, string> ciEnvironment = workspace.EnvironmentVariables.ToDictionary(
            pair => pair.Key,
            pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);
        ciEnvironment["GITHUB_ACTIONS"] = "true";
        ciEnvironment["CI"] = "true";
        DotnetCommandResult ciResult = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", project.ProjectPath, "--check"],
            ciEnvironment,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, ciResult.ExitCode);
        Assert.Contains("CommandLine.csproj - 1 project", ciResult.StandardOutput);
        Assert.DoesNotContain("\u001b[", ciResult.StandardOutput);

        DotnetCommandResult version = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--version"],
            workspace.EnvironmentVariables,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, version.ExitCode);
        Assert.StartsWith($"DotnetTidy {version.StandardOutput.Trim()}", result.StandardOutput);
    }

    [Fact]
    public async Task CommandLine_WithPartialSolution_GroupsDiagnosticsAndKeepsSuccessfulResult()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject valid = CreateProject(
            workspace,
            "ValidCommandLine",
            "namespace ValidCommandLine; internal sealed class Value { }");
        await RestoreAsync(workspace, valid);

        string firstMissing = Path.Combine(workspace.RootPath, "MissingOne", "MissingOne.csproj");
        string secondMissing = Path.Combine(workspace.RootPath, "MissingTwo", "MissingTwo.csproj");
        string solutionPath = Path.Combine(workspace.RootPath, "Partial.slnx");
        WriteSolution(solutionPath, valid.ProjectPath, firstMissing, secondMissing);

        DotnetCommandResult report = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath],
            workspace.EnvironmentVariables,
            TestContext.Current.CancellationToken);

        Assert.Equal(3, report.ExitCode);
        Assert.Contains("Partial.slnx - 3 projects", report.StandardOutput);
        Assert.Contains("ValidCommandLine  Complete", report.StandardOutput);
        Assert.Contains("MissingOne", report.StandardOutput);
        Assert.Contains("MissingTwo", report.StandardOutput);
        Assert.Contains("Errors", report.StandardOutput);
        Assert.DoesNotContain("Diagnostics", report.StandardOutput);
        Assert.Contains("Affects 2 projects.", report.StandardOutput);
        Assert.Equal(1, report.StandardOutput.Split("DTA5003").Length - 1);
        Assert.DoesNotContain("\u001b[", report.StandardOutput);

        DotnetCommandResult verbose = await DotnetCommand.RunAsync(
            workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath, "--verbose"],
            workspace.EnvironmentVariables,
            TestContext.Current.CancellationToken);

        Assert.Equal(3, verbose.ExitCode);
        Assert.Contains("Details", verbose.StandardOutput);
        Assert.Contains("MissingOne, MissingTwo", verbose.StandardOutput);
    }

    private static TemporaryProject CreateProject(
        TemporaryDotnetWorkspace workspace,
        string name,
        string source)
    {
        return TemporaryProject.Create(
            workspace.RootPath,
            name,
            CreateProjectDocument(),
            new Dictionary<string, string> { [$"{name}.cs"] = source });
    }

    private static XDocument CreateProjectDocument()
    {
        return new XDocument(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement(
                    "PropertyGroup",
                    new XElement("TargetFramework", "net10.0"),
                    new XElement("NuGetAudit", "false"))));
    }

    private static async Task RestoreAsync(
        TemporaryDotnetWorkspace workspace,
        TemporaryProject project)
    {
        DotnetCommandResult restore = await workspace.RestoreAsync(
            project,
            TestContext.Current.CancellationToken);
        restore.EnsureSuccess();
    }

    private static void WriteSolution(
        string solutionPath,
        params string[] projectPaths)
    {
        string solutionDirectory = Path.GetDirectoryName(solutionPath)!;
        var solution = new XDocument(new XElement(
            "Solution",
            projectPaths.Select(path => new XElement(
                "Project",
                new XAttribute(
                    "Path",
                    Path.GetRelativePath(solutionDirectory, path))))));

        solution.Save(solutionPath);
    }
}

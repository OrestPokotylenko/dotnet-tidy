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

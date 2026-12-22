using System.Text.Json.Nodes;
using System.Xml.Linq;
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
        TemporaryProject project = TemporaryProject.CreateWithSource(workspace, "Unrestored", "namespace Unrestored; internal sealed class Value { }");

        DependencyAnalysisResult missing = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new DependencyAnalysisRequest(workspace.RootPath, ProjectPath: project.ProjectPath),
            progress: null, TestContext.Current.CancellationToken);

        ProjectAnalysisResult affected = Assert.Single(missing.Projects);
        Assert.Equal(AnalysisCompletion.Incomplete, affected.Completion);
        Assert.Contains(affected.Diagnostics, diagnostic =>
            diagnostic.Id == "DTA5004" &&
            diagnostic.Message.Contains("dotnet restore", StringComparison.Ordinal));

        await workspace.RestoreSuccessfullyAsync(project);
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

        await workspace.RestoreSuccessfullyAsync(consumer);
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
        TemporaryProject restored = TemporaryProject.CreateWithSource(workspace, "Restored", "namespace Restored; internal sealed class Value { }");
        TemporaryProject unrestored = TemporaryProject.CreateWithSource(workspace, "Unrestored", "namespace Unrestored; internal sealed class Value { }");
        await workspace.RestoreSuccessfullyAsync(restored);
        string solutionPath = Path.Combine(workspace.RootPath, "MixedRestore.slnx");
        TemporarySolution.Write(solutionPath, restored.ProjectPath, unrestored.ProjectPath);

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
    public async Task AnalyzeAsync_WithInvalidAssets_DoesNotReportMissingAssets()
    {
        using TemporaryDotnetWorkspace workspace = new();
        TemporaryProject project = TemporaryProject.CreateWithSource(workspace, "InvalidAssets", "namespace InvalidAssets; internal sealed class Value { }");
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
        await workspace.RestoreSuccessfullyAsync(consumer);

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
        TemporaryProject valid = TemporaryProject.CreateWithSource(
            workspace,
            "Valid",
            "namespace Valid; internal sealed class Value { }");
        await workspace.RestoreSuccessfullyAsync(valid);

        string missingPath = Path.Combine(
            workspace.RootPath,
            "Missing",
            "Missing.csproj");
        string unsupportedPath = Path.Combine(
            workspace.RootPath,
            "VisualBasic",
            "VisualBasic.vbproj");
        string solutionPath = Path.Combine(workspace.RootPath, "Mixed.slnx");
        TemporarySolution.Write(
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
        TemporaryProject external = TemporaryProject.CreateWithSource(
            workspace,
            "External",
            "namespace External; public sealed class Marker { }");
        XDocument consumerDocument = TemporaryProject.CreateProjectDocument();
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
        await workspace.RestoreSuccessfullyAsync(consumer);

        string solutionPath = Path.Combine(workspace.RootPath, "Consumer.slnx");
        TemporarySolution.Write(solutionPath, consumer.ProjectPath);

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
        XDocument projectDocument = TemporaryProject.CreateProjectDocument();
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
        await workspace.RestoreSuccessfullyAsync(project);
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
}

using System.Text.Json.Nodes;
using System.Xml.Linq;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.IntegrationTests.Infrastructure;

namespace DotnetTidy.IntegrationTests.Analysis;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class NuGetAuditAnalysisTests
{
    [Fact]
    public async Task AuditWarning_AllowsCompleteAnalysisAndAppearsInDefaultAndVerboseOutput()
    {
        using TemporaryDotnetWorkspace workspace = new();
        using LocalAuditFeed feed = new();
        await CreatePackageAsync(workspace);
        feed.AddTo(workspace);
        TemporaryProject project = CreateConsumer(workspace, "AuditOnly");
        (await workspace.RestoreAsync(project, TestContext.Current.CancellationToken)).EnsureSuccess();

        DependencyAnalysisResult analysis = await AnalyzeAsync(workspace, project);
        ProjectAnalysisResult affected = Assert.Single(analysis.Projects);
        Assert.Equal(AnalysisCompletion.Complete, analysis.Completion);
        Assert.Contains(affected.Diagnostics, diagnostic =>
            diagnostic.Id == "NU1903" && diagnostic.Source == "NuGetAudit" &&
            diagnostic.Severity == AnalysisDiagnosticSeverity.Warning &&
            diagnostic.ProjectPath == project.ProjectPath &&
            diagnostic.TargetFramework == "net10.0");
        Assert.DoesNotContain(affected.Diagnostics, diagnostic =>
            diagnostic.Source == "MSBuildWorkspace");
        Assert.DoesNotContain(affected.Classification!.Declarations, declaration =>
            declaration.Classification == DependencyClassification.Unknown);

        DotnetCommandResult normal = await RunCliAsync(workspace, project, "--check");
        DotnetCommandResult verbose = await RunCliAsync(workspace, project, "--verbose");
        Assert.Equal(0, normal.ExitCode);
        Assert.Equal(0, verbose.ExitCode);
        Assert.Contains("NU1903", normal.StandardOutput);
        Assert.Contains("1/1 projects complete", normal.StandardOutput);
        Assert.DoesNotContain("Analysis incomplete", normal.StandardOutput);
        Assert.Contains("Contexts: AuditOnly (net10.0)", verbose.StandardOutput);
    }

    [Fact]
    public async Task AuditWarning_WithCompilationFailure_PreservesPartialResults()
    {
        using TemporaryDotnetWorkspace workspace = new();
        using LocalAuditFeed feed = new();
        await CreatePackageAsync(workspace);
        feed.AddTo(workspace);
        TemporaryProject project = CreateConsumer(workspace, "BrokenAudit",
            "internal sealed class Broken { MissingType Value; }");
        (await workspace.RestoreAsync(project, TestContext.Current.CancellationToken)).EnsureSuccess();

        DependencyAnalysisResult analysis = await AnalyzeAsync(workspace, project);
        ProjectAnalysisResult affected = Assert.Single(analysis.Projects);
        Assert.Equal(AnalysisCompletion.Incomplete, analysis.Completion);
        Assert.Contains(affected.Diagnostics, diagnostic => diagnostic.Id == "NU1903");
        Assert.Contains(affected.Diagnostics, diagnostic => diagnostic.Source == "Compiler" &&
            diagnostic.Severity == AnalysisDiagnosticSeverity.Error);
        Assert.DoesNotContain(affected.Classification!.Declarations, declaration =>
            declaration.Classification == DependencyClassification.SafeToRemove);
        Assert.Equal(3, (await RunCliAsync(workspace, project, "--check")).ExitCode);
    }

    [Fact]
    public async Task AuditWarning_WithMissingProjectReference_KeepsWorkspaceFailureBlocking()
    {
        using TemporaryDotnetWorkspace workspace = new();
        using LocalAuditFeed feed = new();
        await CreatePackageAsync(workspace);
        feed.AddTo(workspace);
        TemporaryProject project = CreateConsumer(workspace, "MissingReference");
        (await workspace.RestoreAsync(project, TestContext.Current.CancellationToken)).EnsureSuccess();
        XDocument document = XDocument.Load(project.ProjectPath);
        document.Root!.Add(new XElement("ItemGroup", new XElement("ProjectReference",
            new XAttribute("Include", "../Missing/Missing.csproj"))));
        document.Save(project.ProjectPath);

        FrameworkUsageAnalysis usage = Assert.Single((await AssemblyUsageAnalyzer.AnalyzeAsync(
            ProjectEvaluator.Evaluate(project.ProjectPath),
            TestContext.Current.CancellationToken)).Frameworks);
        Assert.Equal(AnalysisStatus.Incomplete, usage.Status);
        Assert.Contains(usage.Diagnostics, diagnostic => diagnostic.Id == "NU1903");
        Assert.Contains(usage.Diagnostics, diagnostic => diagnostic.Source == "MSBuildWorkspace");
        ProjectAnalysisResult affected = Assert.Single((await AnalyzeAsync(workspace, project)).Projects);
        Assert.Equal(AnalysisCompletion.Incomplete, affected.Completion);
        Assert.Contains(affected.Diagnostics, diagnostic => diagnostic.Id == "NU1903");
        Assert.Contains(affected.Diagnostics, diagnostic => diagnostic.Id == "DTA5002");
        Assert.DoesNotContain(affected.Classification!.Declarations, declaration =>
            declaration.Classification == DependencyClassification.SafeToRemove);
    }

    [Fact]
    public async Task PromotedAuditWarning_DoesNotProduceAuthoritativeNegativeEvidence()
    {
        using TemporaryDotnetWorkspace workspace = new();
        using LocalAuditFeed feed = new();
        await CreatePackageAsync(workspace);
        feed.AddTo(workspace);
        TemporaryProject project = CreateConsumer(workspace, "Promoted");
        XDocument document = XDocument.Load(project.ProjectPath);
        document.Root!.Element("PropertyGroup")!.Add(new XElement("WarningsAsErrors", "NU1903"));
        document.Save(project.ProjectPath);
        DotnetCommandResult restore = await workspace.RestoreAsync(project, TestContext.Current.CancellationToken);
        Assert.NotEqual(0, restore.ExitCode);

        ProjectAnalysisResult affected = Assert.Single((await AnalyzeAsync(workspace, project)).Projects);
        Assert.Equal(AnalysisCompletion.Incomplete, affected.Completion);
        Assert.Contains(affected.Diagnostics, diagnostic =>
            diagnostic.Id == "NU1903" && diagnostic.Severity == AnalysisDiagnosticSeverity.Error);
        Assert.DoesNotContain(affected.Classification!.Declarations, declaration =>
            declaration.Classification == DependencyClassification.SafeToRemove);
        Assert.Equal(3, (await RunCliAsync(workspace, project, "--check")).ExitCode);
    }

    [Fact]
    public async Task SharedAuditWarning_GroupsProjectsAndPreservesFrameworkScope()
    {
        using TemporaryDotnetWorkspace workspace = new();
        using LocalAuditFeed feed = new();
        TemporaryProject package = TemporaryProject.CreatePackageProject(
            workspace.RootPath, LocalAuditFeed.PackageId, "1.0.0");
        XDocument packageDocument = XDocument.Load(package.ProjectPath);
        packageDocument.Root!.Element("PropertyGroup")!.Element("TargetFramework")!.ReplaceWith(
            new XElement("TargetFrameworks", "net9.0;net10.0"));
        packageDocument.Save(package.ProjectPath);
        await workspace.CreatePackageAsync(package, TestContext.Current.CancellationToken);
        feed.AddTo(workspace);
        TemporaryProject first = CreateConsumer(workspace, "FirstAudit");
        TemporaryProject second = CreateConsumer(workspace, "SecondAudit");
        XDocument firstDocument = XDocument.Load(first.ProjectPath);
        firstDocument.Root!.Element("PropertyGroup")!.Element("TargetFramework")!.ReplaceWith(
            new XElement("TargetFrameworks", "net9.0;net10.0"));
        firstDocument.Save(first.ProjectPath);
        (await workspace.RestoreAsync(first, TestContext.Current.CancellationToken)).EnsureSuccess();
        (await workspace.RestoreAsync(second, TestContext.Current.CancellationToken)).EnsureSuccess();

        ProjectUsageAnalysis usage = await AssemblyUsageAnalyzer.AnalyzeAsync(
            ProjectEvaluator.Evaluate(first.ProjectPath), TestContext.Current.CancellationToken);
        Assert.Equal(2, usage.Frameworks.Count);
        Assert.All(usage.Frameworks, framework =>
        {
            Assert.Equal(AnalysisStatus.Success, framework.Status);
            Assert.Contains(framework.Diagnostics, diagnostic =>
                diagnostic.Id == "NU1903" && diagnostic.TargetFramework == framework.TargetFramework);
        });

        string solutionPath = Path.Combine(workspace.RootPath, "Audited.slnx");
        new XDocument(new XElement("Solution",
            new XElement("Project", new XAttribute("Path", Path.GetRelativePath(workspace.RootPath, first.ProjectPath))),
            new XElement("Project", new XAttribute("Path", Path.GetRelativePath(workspace.RootPath, second.ProjectPath)))))
            .Save(solutionPath);
        DotnetCommandResult normal = await DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath, "--check"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
        DotnetCommandResult verbose = await DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--solution", solutionPath, "--verbose"],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
        Assert.Equal(0, normal.ExitCode);
        Assert.Equal(0, verbose.ExitCode);
        Assert.Equal(1, normal.StandardOutput.Split("NU1903").Length - 1);
        Assert.Contains("Affects 2 projects", normal.StandardOutput);
        Assert.Contains("FirstAudit (net9.0)", verbose.StandardOutput);
        Assert.Contains("FirstAudit (net10.0)", verbose.StandardOutput);
    }

    [Fact]
    public async Task AuditSourceWithoutDatabase_ReportsAvailabilitySeparately()
    {
        using TemporaryDotnetWorkspace workspace = new();
        using LocalAuditFeed feed = new(provideVulnerabilityData: false);
        await CreatePackageAsync(workspace);
        feed.AddTo(workspace);
        TemporaryProject project = CreateConsumer(workspace, "NoDatabase");
        (await workspace.RestoreAsync(project, TestContext.Current.CancellationToken)).EnsureSuccess();

        ProjectAnalysisResult affected = Assert.Single((await AnalyzeAsync(workspace, project)).Projects);
        Assert.Equal(AnalysisCompletion.Complete, affected.Completion);
        Assert.Contains(affected.Diagnostics, diagnostic =>
            diagnostic.Id == "NU1905" && diagnostic.Source == "NuGetAuditAvailability");
        Assert.DoesNotContain(affected.Diagnostics, diagnostic =>
            diagnostic.Source == "NuGetAudit");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuppressedAssetsDiagnostic_WithOtherCodeOrInvalidGraph_BlocksNegativeEvidence(
        bool invalidGraph)
    {
        using TemporaryDotnetWorkspace workspace = new();
        using LocalAuditFeed feed = new();
        await CreatePackageAsync(workspace);
        feed.AddTo(workspace);
        TemporaryProject project = CreateConsumer(workspace, "OtherAssetsDiagnostic");
        (await workspace.RestoreAsync(project, TestContext.Current.CancellationToken)).EnsureSuccess();
        JsonNode assets = JsonNode.Parse(await File.ReadAllTextAsync(project.AssetsFilePath,
            TestContext.Current.CancellationToken))!;
        JsonObject warning = (JsonObject)assets["logs"]!.AsArray()[0]!;
        if (invalidGraph)
        {
            warning["targetGraphs"] = new JsonArray("net11.0");
        }
        else
        {
            warning["code"] = "NU1605";
        }
        await File.WriteAllTextAsync(project.AssetsFilePath, assets.ToJsonString(),
            TestContext.Current.CancellationToken);

        ProjectAnalysisResult affected = Assert.Single((await AnalyzeAsync(workspace, project)).Projects);
        Assert.Equal(AnalysisCompletion.Incomplete, affected.Completion);
        Assert.Contains(affected.Diagnostics, diagnostic => diagnostic.Source == "NuGetAssets");
        Assert.DoesNotContain(affected.Classification!.Declarations, declaration =>
            declaration.Classification == DependencyClassification.SafeToRemove);
    }

    private static async Task CreatePackageAsync(TemporaryDotnetWorkspace workspace)
    {
        TemporaryProject package = TemporaryProject.CreatePackageProject(
            workspace.RootPath, LocalAuditFeed.PackageId, "1.0.0");
        await workspace.CreatePackageAsync(package, TestContext.Current.CancellationToken);
    }

    private static TemporaryProject CreateConsumer(
        TemporaryDotnetWorkspace workspace, string name, string? source = null)
    {
        XDocument document = new(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0")),
            new XElement("ItemGroup", new XElement("PackageReference",
                new XAttribute("Include", LocalAuditFeed.PackageId),
                new XAttribute("Version", "1.0.0")))));
        return TemporaryProject.Create(workspace.RootPath, name, document,
            new Dictionary<string, string> { ["Marker.cs"] = source ?? "internal sealed class Marker { }" });
    }

    private static Task<DependencyAnalysisResult> AnalyzeAsync(
        TemporaryDotnetWorkspace workspace, TemporaryProject project) =>
        DependencyAnalysisCoordinator.AnalyzeAsync(
            new DependencyAnalysisRequest(workspace.RootPath, ProjectPath: project.ProjectPath),
            progress: null, TestContext.Current.CancellationToken);

    private static Task<DotnetCommandResult> RunCliAsync(
        TemporaryDotnetWorkspace workspace, TemporaryProject project, string option) =>
        DotnetCommand.RunAsync(workspace.RootPath,
            [typeof(TidyCommand).Assembly.Location, "--project", project.ProjectPath, option],
            workspace.EnvironmentVariables, TestContext.Current.CancellationToken);
}

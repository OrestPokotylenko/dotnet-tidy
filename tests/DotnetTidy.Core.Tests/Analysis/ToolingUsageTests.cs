using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using static DotnetTidy.Core.Tests.Analysis.UsageTestData;

namespace DotnetTidy.Core.Tests.Analysis;

public sealed class ToolingUsageTests
{
    [Fact]
    public void Aggregate_WithImportedBuildAsset_RecordsPositiveParticipation()
    {
        using PackageTestDirectory packages = new();
        string asset = "build/Tooling.Package.targets";
        string assetPath = packages.CreatePackageFile("tooling.package", asset);
        DependencyGraph graph = packages.CreateGraph(
        [
            CreatePackageWithAssets(
                "Tooling.Package",
                "tooling.package/1.0.0",
                compile: [],
                build: [asset])
        ]);
        EvaluatedTargetFramework evaluation = CreateEvaluation() with
        {
            ImportedFiles = [assetPath]
        };
        FrameworkUsageAnalysis usage = CreateUsage([]);
        FrameworkAssemblyMappingAnalysis mappings = AssemblyDependencyMapper.Map(
            evaluation,
            graph,
            usage,
            CreateReferences(),
            TestContext.Current.CancellationToken);

        DependencyUsage dependency = Assert.Single(
            DependencyUsageAggregator.Aggregate(
                evaluation,
                graph,
                usage,
                mappings,
                TestContext.Current.CancellationToken).Dependencies);

        Assert.Equal(DependencyUsageStatus.Used, dependency.Status);
        DependencyParticipationEvidence evidence = Assert.Single(
            dependency.ParticipationEvidence!);
        Assert.Equal(DependencyParticipationKind.MsBuildImport, evidence.Kind);
        Assert.Equal(asset, evidence.AssetPath);
    }

    [Fact]
    public void ToolingAssetMatcher_DeduplicatesLogicalOwnersUsingPlatformPaths()
    {
        using PackageTestDirectory packages = new();
        const string Asset = "build/Tool.props";
        string installed = packages.CreatePackageFile("tool", Asset);
        var node = CreatePackageWithAssets("Tool", "tool/1.0.0", [], build: [Asset]);
        var graph = packages.CreateGraph([node]);
        var same = packages.CreateGraph([node with { Id = "TOOL" }]);
        var differentCase = packages.CreateGraph([node with { PackagePath = "TOOL/1.0.0" }]);
        var conflict = packages.CreateGraph([node with { Id = "Another" }]);
        var differentVersion = packages.CreateGraph([node with { Version = "2.0.0" }]);
        var ct = TestContext.Current.CancellationToken;

        var owners = ToolingAssetMatcher.Find([graph, same, differentCase], [installed], [], ct);
        Assert.Single(Assert.Single(owners));
        var paths = ToolingAssetMatcher.Find([graph, differentCase],
            [installed, Path.Combine(packages.PackageFolder, "TOOL", "1.0.0", Asset)], [], ct);
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, paths.Count());
        Assert.Equal(2, Assert.Single(ToolingAssetMatcher.Find([graph, conflict], [installed], [], ct)).Count());
        Assert.Equal(2, Assert.Single(ToolingAssetMatcher.Find([graph, differentVersion], [installed], [], ct)).Count());
    }

    [Fact]
    public void Aggregate_ConflictingToolingOwnersBlockParticipation()
    {
        using PackageTestDirectory packages = new();
        const string Asset = "build/Shared.props";
        string path = packages.CreatePackageFile("shared", Asset);
        var graph = packages.CreateGraph([
            CreatePackageWithAssets("Alpha", "shared/1.0.0", [], build: [Asset]),
            CreatePackageWithAssets("Beta", "shared/1.0.0", [], build: [Asset])
        ]);
        var evaluation = CreateEvaluation() with { ImportedFiles = [path] };
        var usage = CreateUsage([]);
        var ct = TestContext.Current.CancellationToken;
        var mappings = AssemblyDependencyMapper.Map(evaluation, graph, usage, CreateReferences(), ct);

        var result = DependencyUsageAggregator.Aggregate(evaluation, graph, usage, mappings, ct);

        Assert.Equal(AnalysisStatus.Incomplete, result.Status);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "DTU2015");
        Assert.All(result.Dependencies, item =>
        {
            Assert.Equal(DependencyUsageStatus.Unknown, item.Status);
            Assert.False(item.HasReliableParticipation);
        });
    }

    [Fact]
    public void Aggregate_WithBuildAssetPresenceOnly_DoesNotPromoteUsage()
    {
        using PackageTestDirectory packages = new();
        DependencyGraph graph = packages.CreateGraph(
        [
            CreatePackageWithAssets(
                "Tooling.Package",
                "tooling.package/1.0.0",
                compile: [],
                build: ["build/Tooling.Package.targets"])
        ]);
        EvaluatedTargetFramework evaluation = CreateEvaluation();
        FrameworkUsageAnalysis usage = CreateUsage([]);
        FrameworkAssemblyMappingAnalysis mappings = AssemblyDependencyMapper.Map(
            evaluation,
            graph,
            usage,
            CreateReferences(),
            TestContext.Current.CancellationToken);

        DependencyUsage dependency = Assert.Single(
            DependencyUsageAggregator.Aggregate(
                evaluation,
                graph,
                usage,
                mappings,
                TestContext.Current.CancellationToken).Dependencies);

        Assert.Equal(DependencyUsageStatus.NotApplicable, dependency.Status);
        Assert.Empty(dependency.ParticipationEvidence!);
    }
}

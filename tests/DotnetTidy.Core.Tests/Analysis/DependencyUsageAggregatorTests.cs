using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using static DotnetTidy.Core.Tests.Analysis.UsageTestData;

namespace DotnetTidy.Core.Tests.Analysis;

public sealed class DependencyUsageAggregatorTests
{
    [Fact]
    public void Aggregate_WithCompleteEvidence_ReturnsExpectedStatuses()
    {
        using PackageTestDirectory packages = new();
        string usedPath = packages.CreateAsset("used.package", "Used.dll");
        string unusedPath = packages.CreateAsset("unused.package", "Unused.dll");
        DependencyGraph graph = packages.CreateGraph(
        [
            CreatePackage("Used.Package", "used.package/1.0.0", ["ref/net10.0/Used.dll"]),
            CreatePackage("Unused.Package", "unused.package/1.0.0", ["ref/net10.0/Unused.dll"]),
            CreatePackage("Runtime.Only", "runtime.only/1.0.0", []),
            CreatePackage("Missing.Package", "missing.package/1.0.0", ["ref/net10.0/Missing.dll"])
        ]);
        FrameworkUsageAnalysis usage = CreateUsage(
        [
            CreateAssembly("Used", usedPath, true),
            CreateAssembly("Unused", unusedPath, false)
        ]);
        FrameworkAssemblyMappingAnalysis mappings = AssemblyDependencyMapper.Map(
            CreateEvaluation(),
            graph,
            usage,
            CreateReferences(),
            TestContext.Current.CancellationToken);

        FrameworkDependencyUsageAnalysis result =
            DependencyUsageAggregator.Aggregate(
                CreateEvaluation(),
                graph,
                usage,
                mappings,
                TestContext.Current.CancellationToken);

        Assert.Equal(DependencyUsageStatus.Used, Get(result, "Used.Package").Status);
        Assert.Equal(DependencyUsageStatus.NotUsed, Get(result, "Unused.Package").Status);
        Assert.Equal(DependencyUsageStatus.NotApplicable, Get(result, "Runtime.Only").Status);
        DependencyUsage missing = Get(result, "Missing.Package");
        Assert.Equal(DependencyUsageStatus.Unknown, missing.Status);
        Assert.Equal("DTU2006", Assert.Single(missing.Diagnostics).Id);
        Assert.Contains("not found in any configured package folder", missing.Diagnostics[0].Message);
        Assert.Contains("ref/net10.0/Missing.dll", missing.Diagnostics[0].Message);
        Assert.Contains("dotnet restore", missing.Diagnostics[0].Message);
    }

    [Fact]
    public void Aggregate_WithInstalledButUnobservedAsset_DoesNotSuggestRestoring()
    {
        using PackageTestDirectory packages = new();
        packages.CreateAsset("example", "Example.dll");
        DependencyNode package = CreatePackage("Example", "example/1.0.0", ["ref/net10.0/Example.dll"]);

        DependencyUsage result = Assert.Single(AggregateWithoutReferences(packages.CreateGraph([package])).Dependencies);

        Assert.Equal(DependencyUsageStatus.Unknown, result.Status);
        AnalysisDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("DTU2006", diagnostic.Id);
        Assert.Contains("without a matching Roslyn reference", diagnostic.Message);
        Assert.DoesNotContain("dotnet restore", diagnostic.Message);
    }

    [Fact]
    public void Aggregate_WithConflictingOwners_PreservesAmbiguityForBothPackages()
    {
        using PackageTestDirectory packages = new();
        string path = packages.CreateAsset("shared", "Shared.dll");
        DependencyGraph graph = packages.CreateGraph(
        [
            CreatePackage("First", "shared/1.0.0", ["ref/net10.0/Shared.dll"]),
            CreatePackage("Second", "shared/1.0.0", ["ref/net10.0/Shared.dll"])
        ]);
        FrameworkUsageAnalysis usage = CreateUsage([CreateAssembly("Shared", path, true)]);
        EvaluatedTargetFramework evaluation = CreateEvaluation();
        CancellationToken ct = TestContext.Current.CancellationToken;
        FrameworkAssemblyMappingAnalysis mappings = AssemblyDependencyMapper.Map(
            evaluation, graph, usage, CreateReferences(), ct);

        FrameworkDependencyUsageAnalysis result = DependencyUsageAggregator.Aggregate(
            evaluation, graph, usage, mappings, ct);

        Assert.Equal(2, result.Dependencies.Count);
        Assert.All(result.Dependencies, dependency =>
        {
            Assert.Equal(DependencyUsageStatus.Unknown, dependency.Status);
            Assert.Equal("DTU2005", Assert.Single(dependency.Diagnostics).Id);
        });
    }

    [Fact]
    public void Aggregate_WithMissingAndUnobservedAssets_SeparatesAndOrdersProblems()
    {
        using PackageTestDirectory packages = new();
        packages.CreateAsset("mixed", "Present.dll");
        DependencyNode package = CreatePackage("Mixed", "mixed/1.0.0",
            ["ref/net10.0/Z.dll", "ref/net10.0/Present.dll", "ref/net10.0/A.dll"]);

        DependencyUsage result = Assert.Single(AggregateWithoutReferences(packages.CreateGraph([package])).Dependencies);

        Assert.Equal(DependencyUsageStatus.Unknown, result.Status);
        AnalysisDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("DTU2006", diagnostic.Id);
        Assert.Contains("package folder: 'ref/net10.0/A.dll', 'ref/net10.0/Z.dll'", diagnostic.Message);
        Assert.Contains("without a matching Roslyn reference: 'ref/net10.0/Present.dll'", diagnostic.Message);
        Assert.Contains("Check MSBuild reference resolution", diagnostic.Message);
    }

    [Theory]
    [InlineData(true, "package installation path")]
    [InlineData(false, "package folders")]
    public void Aggregate_WithMissingInstallationMetadata_ReportsUnavailableInformation(
        bool missingPath,
        string expected)
    {
        using PackageTestDirectory packages = new();
        DependencyNode package = CreatePackage("Example", "example/1.0.0", ["ref/net10.0/Example.dll"]);
        DependencyGraph graph = missingPath
            ? packages.CreateGraph([package with { PackagePath = null }])
            : packages.CreateGraph([package]) with
            {
                PackageFolders = []
            };

        DependencyUsage result = Assert.Single(AggregateWithoutReferences(graph).Dependencies);

        Assert.Equal(DependencyUsageStatus.Unknown, result.Status);
        AnalysisDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("DTU2006", diagnostic.Id);
        Assert.Contains($"restore metadata lacks the {expected}", diagnostic.Message);
        Assert.Contains("ref/net10.0/Example.dll", diagnostic.Message);
        Assert.Contains("dotnet restore", diagnostic.Message);
        Assert.DoesNotContain("not found", diagnostic.Message);
    }

    private static FrameworkDependencyUsageAnalysis AggregateWithoutReferences(DependencyGraph graph)
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation();
        FrameworkUsageAnalysis usage = CreateUsage([]);
        CancellationToken ct = TestContext.Current.CancellationToken;
        FrameworkAssemblyMappingAnalysis mappings = AssemblyDependencyMapper.Map(
            evaluation, graph, usage, CreateReferences(), ct);
        return DependencyUsageAggregator.Aggregate(evaluation, graph, usage, mappings, ct);
    }

    [Fact]
    public void Aggregate_WithIncompleteAnalysis_DoesNotPromotePositiveEvidence()
    {
        using PackageTestDirectory packages = new();
        string assetPath = packages.CreateAsset("used.package", "Used.dll");
        DependencyGraph graph = packages.CreateGraph(
        [
            CreatePackage("Used.Package", "used.package/1.0.0", ["ref/net10.0/Used.dll"])
        ]);
        FrameworkUsageAnalysis usage = CreateUsage(
            [CreateAssembly("Used", assetPath, true)],
            AnalysisStatus.Incomplete);
        FrameworkAssemblyMappingAnalysis mappings = AssemblyDependencyMapper.Map(
            CreateEvaluation(),
            graph,
            usage,
            CreateReferences(),
            TestContext.Current.CancellationToken);

        DependencyUsage dependency = Assert.Single(
            DependencyUsageAggregator.Aggregate(
                CreateEvaluation(),
                graph,
                usage,
                mappings,
                TestContext.Current.CancellationToken).Dependencies);

        Assert.Equal(DependencyUsageStatus.Unknown, dependency.Status);
    }

    [Fact]
    public void Aggregate_WithUsedTransitiveDependency_DoesNotMarkParentUsed()
    {
        using PackageTestDirectory packages = new();
        string parentPath = packages.CreateAsset("parent.package", "Parent.dll");
        string childPath = packages.CreateAsset("child.package", "Child.dll");
        DependencyNode parent = CreatePackage(
            "Parent.Package",
            "parent.package/1.0.0",
            ["ref/net10.0/Parent.dll"]);
        DependencyNode child = CreatePackage(
            "Child.Package",
            "child.package/1.0.0",
            ["ref/net10.0/Child.dll"],
            isDirect: false);
        DependencyGraph graph = packages.CreateGraph(
            [parent, child],
            [new DependencyEdge("Parent.Package", "Child.Package", "[1.0.0, )")]);
        FrameworkUsageAnalysis usage = CreateUsage(
        [
            CreateAssembly("Parent", parentPath, false),
            CreateAssembly("Child", childPath, true)
        ]);
        FrameworkAssemblyMappingAnalysis mappings = AssemblyDependencyMapper.Map(
            CreateEvaluation(),
            graph,
            usage,
            CreateReferences(),
            TestContext.Current.CancellationToken);

        FrameworkDependencyUsageAnalysis result =
            DependencyUsageAggregator.Aggregate(
                CreateEvaluation(),
                graph,
                usage,
                mappings,
                TestContext.Current.CancellationToken);

        Assert.Equal(DependencyUsageStatus.NotUsed, Get(result, "Parent.Package").Status);
        Assert.Equal(DependencyUsageStatus.Used, Get(result, "Child.Package").Status);
        Assert.False(Get(result, "Child.Package").IsDirectDependency);
    }

    [Fact]
    public void Aggregate_WithNonCompilingProjectReference_ReturnsDeclarationNotApplicable()
    {
        using PackageTestDirectory packages = new();
        string projectPath = Path.Combine(packages.PackageFolder, "Tools", "Tools.csproj");
        var reference = new ProjectReference(
            projectPath,
            DefiningProjectPath: Path.Combine(packages.PackageFolder, "Root.csproj"),
            ReferenceOutputAssembly: false,
            IncludeAssets: null,
            ExcludeAssets: null,
            PrivateAssets: "all");
        EvaluatedTargetFramework evaluation = CreateEvaluation([reference]);
        DependencyGraph graph = packages.CreateGraph([]);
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
        Assert.True(dependency.IsDeclarationOnly);
        Assert.Equal("all", dependency.ProjectReference!.PrivateAssets);
        Assert.Contains("not a removal-safety conclusion", dependency.Diagnostics[0].Message);
    }
}

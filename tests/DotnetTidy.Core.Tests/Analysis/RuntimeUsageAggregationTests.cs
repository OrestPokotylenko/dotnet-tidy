using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using static DotnetTidy.Core.Tests.Analysis.UsageTestData;

namespace DotnetTidy.Core.Tests.Analysis;

public sealed class RuntimeUsageAggregationTests
{
    [Theory]
    [InlineData("Probe.Other", "Probe.dll", false)]
    [InlineData("Probe.Other", "Probe.Other.dll", true)]
    [InlineData("Probe.dll", "Probe.dll", false)]
    [InlineData("Probe, Version=1.0.0.0", "Probe.dll", false)]
    [InlineData("Probe.resources", "Probe.resources.dll", false)]
    public void Aggregate_AssemblyIdentityRequiresExactSimpleName(string name, string file, bool matches)
    {
        using PackageTestDirectory packages = new();
        var node = CreateRuntimePackage("Owner", ["lib/net10.0/" + file]);
        var result = WithRequest(packages.CreateGraph([node]), name);
        Assert.Equal(matches, Assert.Single(result.Dependencies).RuntimeUsage?.Count > 0);
    }

    [Theory]
    [InlineData("inventory", "DTU2003")]
    [InlineData("missing", "DTU2006")]
    [InlineData("ambiguous", "DTU2005")]
    [InlineData("incomplete", "DTU2001")]
    [InlineData("runtime", "DTU2004")]
    [InlineData("used", "DTU2002")]
    [InlineData("import", "DTU2011")]
    public void Aggregate_RuntimeRequestPreservesOrdinaryEvidence(string scenario, string diagnostic)
    {
        using PackageTestDirectory packages = new();
        var package = CreateRuntimePackage("Owner", ["lib/net10.0/Probe.dll"]);
        package = package with
        {
            Assets = package.Assets with
            {
                Compile = scenario is "missing" or "ambiguous" or "used" ? ["ref/net10.0/Probe.dll"] : [],
                HasLibraryInventory = scenario != "inventory",
                Build = scenario == "import" ? ["build/Owner.targets"] : []
            }
        };
        var graph = packages.CreateGraph(scenario == "ambiguous"
            ? [package, package with { Id = "Other", Assets = package.Assets with { Runtime = [] } }]
            : [package]);
        var usage = CreateUsage(scenario is "ambiguous" or "used"
            ? [CreateAssembly("Probe", packages.CreateAsset("owner", "Probe.dll"), true)] : [],
            scenario == "incomplete" ? AnalysisStatus.Incomplete : AnalysisStatus.Success);
        var evaluation = CreateEvaluation() with
        {
            ImportedFiles = scenario == "import" ? [packages.CreatePackageFile("owner", "build/Owner.targets")] : []
        };
        var result = Get(WithRequest(graph, "Probe", usage, evaluation), "Owner");
        Assert.Equal(diagnostic, Assert.Single(result.Diagnostics).Id);
        Assert.Equal(scenario switch
        {
            "runtime" => DependencyUsageStatus.NotApplicable,
            "used" or "import" => DependencyUsageStatus.Used,
            _ => DependencyUsageStatus.Unknown
        }, result.Status);
        Assert.Single(result.RuntimeUsage ?? []);
    }

    [Theory]
    [InlineData("linux-x64", "probe", "libprobe.so", true)]
    [InlineData("osx-arm64", "probe", "libprobe.dylib", true)]
    [InlineData("linux-x64", "probe", "libprobe.so.1", false)]
    [InlineData("linux-x64", "probe.so.1", "libprobe.so.1", true)]
    [InlineData("linux-x64", "Probe", "libprobe.so", false)]
    [InlineData("win-x64", "probe.so", "probe.dll", false)]
    [InlineData("win-x64", "Probe", "probe.dll", true)]
    [InlineData("linux-x64", "/tmp/probe", "libprobe.so", false)]
    [InlineData("linux-x64", "probe", "libprobe", true)]
    [InlineData("osx-x64", "probe", "libprobe", true)]
    [InlineData("win-x64", "probe", "libprobe.so", false)]
    [InlineData("linux-x64", "probe", "probe.dll", false)]
    [InlineData("linux-x64", "Probe.dll", "probe.dll", false)]
    [InlineData("linux-x64", "probe", "libprobe.dylib", false)]
    [InlineData("osx-x64", "probe", "libprobe.so", false)]
    [InlineData("unknown", "probe", "libprobe.so", false)]
    [InlineData("unknown", "libprobe.so", "libprobe.so", true)]
    [InlineData("linux-x64", "plugins/probe", "libprobe.so", false)]
    [InlineData("linux-x64", "plugins/probe", "probe.so", true)]
    [InlineData("linux-x64", "plugins/libprobe.so", "libprobe.so", true)]
    [InlineData("linux-x64", "/plugins/probe", "probe.so", false)]
    public void Match_NativeNamesRespectPlatformConventions(string rid, string name, string file, bool matched)
    {
        using PackageTestDirectory packages = new();
        string path = $"runtimes/{rid}/native/{file}";
        var node = CreateRuntimePackage("Owner", [path]);
        var candidate = node with
        {
            Assets = node.Assets with
            {
                Native = [],
                RuntimeTargets = [new(path, rid, "native")]
            }
        };
        foreach (var graph in new[] { packages.CreateGraph([node]) with { RuntimeIdentifier = rid }, packages.CreateGraph([candidate]) })
        {
            var result = RuntimeAssetMatcher.Find(graph,
                [new(RuntimeUsageKind.PInvoke, name, null, "DllImport")], [], TestContext.Current.CancellationToken);
            Assert.Equal(matched, result.Contains(node.Id));
        }
    }

    [Fact]
    public void Match_DirectLoaderUsesExactFileWithoutAliasAmbiguity()
    {
        using PackageTestDirectory packages = new();
        var exact = CreateRuntimePackage("Exact", ["runtimes/linux-x64/native/probe"]);
        var alias = CreateRuntimePackage("Alias", ["runtimes/linux-x64/native/libprobe.so"]);
        var graph = packages.CreateGraph([exact, alias]) with { RuntimeIdentifier = "linux-x64" };
        List<AnalysisDiagnostic> diagnostics = [];
        var result = RuntimeAssetMatcher.Find(graph,
            [new(RuntimeUsageKind.NativeLibraryLoad, "probe", null, "Load")], diagnostics, TestContext.Current.CancellationToken);
        Assert.Empty(diagnostics);
        Assert.Single(result[exact.Id]);
        Assert.Empty(result[alias.Id]);
    }

    [Fact]
    public void Match_ManagedPathRespectsTargetCasingWithoutChangingIdentityMatching()
    {
        using PackageTestDirectory packages = new();
        var node = CreateRuntimePackage("Owner", ["lib/net10.0/Probe.dll"]);
        var result = RuntimeAssetMatcher.Find(packages.CreateGraph([node]) with
        {
            RuntimeIdentifier = "linux-x64"
        },
            [new(RuntimeUsageKind.AssemblyPath, "/tmp/probe.dll", null, "LoadFile"),
             new(RuntimeUsageKind.AssemblyLoad, "probe", null, "Load")], [], TestContext.Current.CancellationToken);
        Assert.Equal(RuntimeUsageKind.AssemblyLoad, Assert.Single(result[node.Id]).Kind);
    }

    [Fact]
    public void Match_ManagedPathExcludesResourcesAndNativeAssetsAndReportsIdentityConstraints()
    {
        using PackageTestDirectory packages = new();
        var node = CreateRuntimePackage("Owner", ["lib/net10.0/Probe.Core.dll"]);
        var other = CreateRuntimePackage("Native", ["runtimes/win/native/Probe.Core.dll"]);
        other = other with
        {
            Assets = other.Assets with
            {
                RuntimeTargets = [new("runtimes/win/lib/net10.0/Probe.Core.dll", "win", "resource")]
            }
        };
        List<AnalysisDiagnostic> diagnostics = [];
        var result = RuntimeAssetMatcher.Find(packages.CreateGraph([node, other]),
            [new(RuntimeUsageKind.AssemblyPath, @"C:\plugins\Probe.Core.dll", null, "LoadFrom"),
             new(RuntimeUsageKind.AssemblyLoad, "Probe.Core, Version=1.0.0.0, Culture=neutral", null, "Load")],
            diagnostics, TestContext.Current.CancellationToken);
        Assert.Equal(RuntimeUsageKind.AssemblyPath, Assert.Single(result[node.Id]).Kind);
        Assert.Empty(result[other.Id]);
        Assert.Equal("DTU2016", Assert.Single(diagnostics).Id);
    }

    [Fact]
    public void Aggregate_ConcreteTargetDoesNotMatchUnselectedCandidates()
    {
        using PackageTestDirectory packages = new();
        var node = CreateRuntimePackage("Owner", []);
        node = node with { Assets = node.Assets with { RuntimeTargets = [new("runtimes/linux-x64/lib/net10.0/Probe.dll", "linux-x64", "runtime")] } };
        var graph = packages.CreateGraph([node]) with { RuntimeIdentifier = "win-x64" };
        Assert.Empty(Assert.Single(WithRequest(graph, "Probe").Dependencies).RuntimeUsage ?? []);
    }

    private static FrameworkDependencyUsageAnalysis WithRequest(DependencyGraph graph, string name,
        FrameworkUsageAnalysis? usage = null, EvaluatedTargetFramework? evaluation = null)
    {
        evaluation ??= CreateEvaluation() with { RuntimeIdentifier = graph.RuntimeIdentifier };
        usage = (usage ?? CreateUsage([])) with
        {
            RuntimeIdentifier = graph.RuntimeIdentifier,
            RuntimeUsage = [new(RuntimeUsageKind.AssemblyLoad, name, "Consumer.cs", "Assembly.Load")]
        };
        var ct = TestContext.Current.CancellationToken;
        var mappings = AssemblyDependencyMapper.Map(evaluation, graph, usage, CreateReferences(), ct);
        return DependencyUsageAggregator.Aggregate(evaluation, graph, usage, mappings, ct);
    }

    [Fact]
    public void Aggregate_WithAmbiguousOrMismatchedRuntimeEvidence_DoesNotPromoteUsage()
    {
        using PackageTestDirectory packages = new();
        DependencyNode first = CreateRuntimePackage(
            "First.Package",
            ["runtimes/win-x64/native/shared.dll"]);
        DependencyNode second = CreateRuntimePackage(
            "Second.Package",
            ["runtimes/win-x64/native/shared.dll"]);
        DependencyNode managed = CreateRuntimePackage(
            "Managed.Package",
            ["runtime/Managed.dll"]);
        DependencyGraph graph = packages.CreateGraph([first, second, managed]);
        EvaluatedTargetFramework evaluation = CreateEvaluation();
        FrameworkUsageAnalysis usage = CreateUsage([]) with
        {
            RuntimeUsage =
            [
                new RuntimeUsageEvidence(
                    RuntimeUsageKind.NativeLibraryLoad,
                    "shared.dll",
                    "Consumer.cs",
                    "NativeLibrary.Load requests 'shared.dll'."),
                new RuntimeUsageEvidence(
                    RuntimeUsageKind.PInvoke,
                    "Managed",
                    "Consumer.cs",
                    "DllImport specifies native library 'Managed'.")
            ]
        };
        FrameworkAssemblyMappingAnalysis mappings = AssemblyDependencyMapper.Map(
            evaluation,
            graph,
            usage,
            CreateReferences(),
            TestContext.Current.CancellationToken);

        FrameworkDependencyUsageAnalysis result = DependencyUsageAggregator.Aggregate(
            evaluation,
            graph,
            usage,
            mappings,
            TestContext.Current.CancellationToken);

        Assert.All(result.Dependencies, dependency =>
        {
            Assert.Equal(DependencyUsageStatus.NotApplicable, dependency.Status);
            Assert.Empty(dependency.RuntimeUsage ?? []);
        });
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "DTU2017");
    }

    [Fact]
    public void Analyze_WithRuntimeContexts_SelectsOnlyExactMatch()
    {
        using PackageTestDirectory packages = new();
        EvaluatedTargetFramework evaluation = CreateEvaluation() with
        {
            RuntimeIdentifier = "win-x64"
        };
        var project = new EvaluatedProject("Root.csproj", [evaluation]);
        DependencyGraph matching = packages.CreateGraph(
            [CreatePackage("Windows.Package", "windows.package/1.0.0", [])]) with
        {
            RuntimeIdentifier = "win-x64"
        };
        DependencyGraph incompatible = packages.CreateGraph(
            [CreatePackage("Linux.Package", "linux.package/1.0.0", [])]) with
        {
            RuntimeIdentifier = "linux-x64"
        };
        FrameworkUsageAnalysis usage = CreateUsage([]) with
        {
            RuntimeIdentifier = "win-x64"
        };
        ReferenceResolutionAnalysis references = CreateReferences() with
        {
            RuntimeIdentifier = "win-x64"
        };

        ProjectDependencyUsageAnalysis result = DependencyUsageAnalyzer.Analyze(
            project,
            [incompatible, matching],
            new ProjectUsageAnalysis(project.Path, [usage]),
            [references],
            TestContext.Current.CancellationToken);

        DependencyUsage dependency = Assert.Single(
            Assert.Single(result.Frameworks).Dependencies);
        Assert.Equal("Windows.Package", dependency.Id);
    }
}

using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;

namespace DotnetTidy.Core.Tests.Analysis;

public sealed class DependencyUsageAggregatorTests : IDisposable
{
    private readonly string _packageFolder = Path.Combine(
        Path.GetTempPath(),
        "DotnetTidy.Core.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void Aggregate_WithCompleteEvidence_ReturnsExpectedStatuses()
    {
        string usedPath = CreateAsset("used.package", "Used.dll");
        string unusedPath = CreateAsset("unused.package", "Unused.dll");
        DependencyGraph graph = CreateGraph(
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
        CreateAsset("example", "Example.dll");
        DependencyNode package = CreatePackage("Example", "example/1.0.0", ["ref/net10.0/Example.dll"]);

        DependencyUsage result = Assert.Single(AggregateWithoutReferences(CreateGraph([package])).Dependencies);

        Assert.Equal(DependencyUsageStatus.Unknown, result.Status);
        AnalysisDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("DTU2006", diagnostic.Id);
        Assert.Contains("without a matching Roslyn reference", diagnostic.Message);
        Assert.DoesNotContain("dotnet restore", diagnostic.Message);
    }

    [Fact]
    public void Aggregate_WithConflictingOwners_PreservesAmbiguityForBothPackages()
    {
        string path = CreateAsset("shared", "Shared.dll");
        DependencyGraph graph = CreateGraph(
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
        CreateAsset("mixed", "Present.dll");
        DependencyNode package = CreatePackage("Mixed", "mixed/1.0.0",
            ["ref/net10.0/Z.dll", "ref/net10.0/Present.dll", "ref/net10.0/A.dll"]);

        DependencyUsage result = Assert.Single(AggregateWithoutReferences(CreateGraph([package])).Dependencies);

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
        DependencyNode package = CreatePackage("Example", "example/1.0.0", ["ref/net10.0/Example.dll"]);
        DependencyGraph graph = missingPath
            ? CreateGraph([package with { PackagePath = null }])
            : CreateGraph([package]) with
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
        string assetPath = CreateAsset("used.package", "Used.dll");
        DependencyGraph graph = CreateGraph(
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
    public void Aggregate_WithImportedBuildAsset_RecordsPositiveParticipation()
    {
        string asset = "build/Tooling.Package.targets";
        string assetPath = CreatePackageFile("tooling.package", asset);
        DependencyGraph graph = CreateGraph(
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
        const string Asset = "build/Tool.props";
        string installed = CreatePackageFile("tool", Asset);
        var node = CreatePackageWithAssets("Tool", "tool/1.0.0", [], build: [Asset]);
        var graph = CreateGraph([node]);
        var same = CreateGraph([node with { Id = "TOOL" }]);
        var differentCase = CreateGraph([node with { PackagePath = "TOOL/1.0.0" }]);
        var conflict = CreateGraph([node with { Id = "Another" }]);
        var differentVersion = CreateGraph([node with { Version = "2.0.0" }]);
        var ct = TestContext.Current.CancellationToken;

        var owners = ToolingAssetMatcher.Find([graph, same, differentCase], [installed], [], ct);
        Assert.Single(Assert.Single(owners));
        var paths = ToolingAssetMatcher.Find([graph, differentCase],
            [installed, Path.Combine(_packageFolder, "TOOL", "1.0.0", Asset)], [], ct);
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, paths.Count());
        Assert.Equal(2, Assert.Single(ToolingAssetMatcher.Find([graph, conflict], [installed], [], ct)).Count());
        Assert.Equal(2, Assert.Single(ToolingAssetMatcher.Find([graph, differentVersion], [installed], [], ct)).Count());
    }

    [Fact]
    public void Aggregate_ConflictingToolingOwnersBlockParticipation()
    {
        const string Asset = "build/Shared.props";
        string path = CreatePackageFile("shared", Asset);
        var graph = CreateGraph([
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
        DependencyGraph graph = CreateGraph(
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

    [Fact]
    public void Aggregate_WithAmbiguousOrMismatchedRuntimeEvidence_DoesNotPromoteUsage()
    {
        DependencyNode first = CreateRuntimePackage(
            "First.Package",
            ["runtimes/win-x64/native/shared.dll"]);
        DependencyNode second = CreateRuntimePackage(
            "Second.Package",
            ["runtimes/win-x64/native/shared.dll"]);
        DependencyNode managed = CreateRuntimePackage(
            "Managed.Package",
            ["runtime/Managed.dll"]);
        DependencyGraph graph = CreateGraph([first, second, managed]);
        EvaluatedTargetFramework evaluation = CreateEvaluation();
        FrameworkUsageAnalysis usage = CreateUsage([]) with
        {
            RuntimeUsage =
            [
                new RuntimeUsageEvidence(
                    RuntimeUsageKind.NativeLibraryLoad,
                    "shared",
                    "Consumer.cs",
                    "NativeLibrary.Load loads 'shared'."),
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
            Assert.Equal(DependencyUsageStatus.NotApplicable, dependency.Status));
    }

    [Fact]
    public void Aggregate_WithUsedTransitiveDependency_DoesNotMarkParentUsed()
    {
        string parentPath = CreateAsset("parent.package", "Parent.dll");
        string childPath = CreateAsset("child.package", "Child.dll");
        DependencyNode parent = CreatePackage(
            "Parent.Package",
            "parent.package/1.0.0",
            ["ref/net10.0/Parent.dll"]);
        DependencyNode child = CreatePackage(
            "Child.Package",
            "child.package/1.0.0",
            ["ref/net10.0/Child.dll"],
            isDirect: false);
        DependencyGraph graph = CreateGraph(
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
        string projectPath = Path.Combine(_packageFolder, "Tools", "Tools.csproj");
        var reference = new ProjectReference(
            projectPath,
            DefiningProjectPath: Path.Combine(_packageFolder, "Root.csproj"),
            ReferenceOutputAssembly: false,
            IncludeAssets: null,
            ExcludeAssets: null,
            PrivateAssets: "all");
        EvaluatedTargetFramework evaluation = CreateEvaluation([reference]);
        DependencyGraph graph = CreateGraph([]);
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

    [Fact]
    public void Analyze_WithRuntimeContexts_SelectsOnlyExactMatch()
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation() with
        {
            RuntimeIdentifier = "win-x64"
        };
        var project = new EvaluatedProject("Root.csproj", [evaluation]);
        DependencyGraph matching = CreateGraph(
            [CreatePackage("Windows.Package", "windows.package/1.0.0", [])]) with
        {
            RuntimeIdentifier = "win-x64"
        };
        DependencyGraph incompatible = CreateGraph(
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

    public void Dispose()
    {
        if (Directory.Exists(_packageFolder))
        {
            Directory.Delete(_packageFolder, recursive: true);
        }
    }

    private string CreateAsset(string packagePath, string name)
    {
        string path = Path.Combine(
            _packageFolder,
            packagePath,
            "1.0.0",
            "ref",
            "net10.0",
            name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return Path.GetFullPath(path);
    }

    private string CreatePackageFile(string packagePath, string relativePath)
    {
        string path = Path.Combine(
            _packageFolder,
            packagePath,
            "1.0.0",
            relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return Path.GetFullPath(path);
    }

    private DependencyGraph CreateGraph(
        IReadOnlyList<DependencyNode> nodes,
        IReadOnlyList<DependencyEdge>? edges = null)
    {
        return new DependencyGraph(
            "net10.0",
            RuntimeIdentifier: null,
            [_packageFolder],
            nodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase),
            edges ?? []);
    }

    private static DependencyNode CreatePackage(
        string id,
        string packagePath,
        IReadOnlyList<string> compile,
        bool isDirect = true)
    {
        return CreatePackageWithAssets(
            id,
            packagePath,
            compile,
            isDirect: isDirect);
    }

    private static DependencyNode CreatePackageWithAssets(
        string id,
        string packagePath,
        IReadOnlyList<string> compile,
        IReadOnlyList<string>? build = null,
        IReadOnlyList<string>? analyzers = null,
        bool isDirect = true)
    {
        return new DependencyNode(
            id,
            "1.0.0",
            DependencyType.Package,
            isDirect,
            packagePath,
            ProjectPath: null,
            new DependencyAssets(
                compile,
                Runtime: [],
                Native: [],
                Build: build ?? [],
                BuildTransitive: [],
                BuildMultiTargeting: [],
                Analyzers: analyzers ?? [],
                ContentFiles: [],
                RuntimeTargets: [],
                Resources: [],
                Tools: [],
                HasLibraryInventory: true));
    }

    private static DependencyNode CreateRuntimePackage(
        string id,
        IReadOnlyList<string> native)
    {
        return new DependencyNode(
            id,
            "1.0.0",
            DependencyType.Package,
            IsDirectDependency: true,
            PackagePath: id.ToLowerInvariant() + "/1.0.0",
            ProjectPath: null,
            new DependencyAssets(
                Compile: [],
                Runtime: native.Any(asset => asset.Contains("/native/", StringComparison.OrdinalIgnoreCase)) ? [] : native,
                Native: native.Any(asset => asset.Contains("/native/", StringComparison.OrdinalIgnoreCase)) ? native : [],
                Build: [],
                BuildTransitive: [],
                BuildMultiTargeting: [],
                Analyzers: [],
                ContentFiles: [],
                RuntimeTargets: [],
                Resources: [],
                Tools: [],
                HasLibraryInventory: true));
    }

    private static AssemblyUsage CreateAssembly(
        string name,
        string path,
        bool used)
    {
        return new AssemblyUsage(
            $"{name}, Version=1.0.0.0",
            name,
            "1.0.0.0",
            path,
            ReferencedProjectPath: null,
            used);
    }

    private static EvaluatedTargetFramework CreateEvaluation(
        IReadOnlyList<ProjectReference>? projectReferences = null)
    {
        return new EvaluatedTargetFramework(
            "net10.0",
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null,
            AssetsFilePath: string.Empty,
            ManagePackageVersionsCentrally: false,
            CentralPackageTransitivePinningEnabled: false,
            CentralPackageVersionOverrideEnabled: true,
            PackageReferences: [],
            projectReferences ?? [],
            AssemblyReferences: [],
            CentralPackageVersions: []);
    }

    private static FrameworkUsageAnalysis CreateUsage(
        IReadOnlyList<AssemblyUsage> assemblies,
        AnalysisStatus status = AnalysisStatus.Success)
    {
        return new FrameworkUsageAnalysis(
            "net10.0",
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null,
            status,
            assemblies,
            Diagnostics: []);
    }

    private static ReferenceResolutionAnalysis CreateReferences()
    {
        return new ReferenceResolutionAnalysis(
            "net10.0",
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null,
            AnalysisStatus.Success,
            References: [],
            Diagnostics: []);
    }

    private static DependencyUsage Get(
        FrameworkDependencyUsageAnalysis result,
        string id)
    {
        return Assert.Single(result.Dependencies, dependency => dependency.Id == id);
    }
}

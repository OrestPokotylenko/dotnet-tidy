using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;

namespace DotnetTidy.Core.Tests.Analysis;

public sealed class AssemblyDependencyMapperTests : IDisposable
{
    private readonly string _temporaryPath = Path.Combine(
        Path.GetTempPath(),
        "DotnetTidy.Core.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void Map_WithPackagePaths_UsesPhysicalPathsInsteadOfAssemblyNames()
    {
        string firstPath = CreatePackageAsset("first.package", "Shared.dll");
        string secondPath = CreatePackageAsset("second.package", "Shared.dll");
        DependencyGraph graph = CreateGraph(
        [
            CreatePackage("First.Package", "first.package/1.0.0", "Shared.dll"),
            CreatePackage("Second.Package", "second.package/1.0.0", "Shared.dll")
        ]);
        FrameworkUsageAnalysis usage = CreateUsage(
        [
            CreateAssembly("Shared", firstPath, isUsed: true),
            CreateAssembly("Shared", secondPath, isUsed: false)
        ]);

        FrameworkAssemblyMappingAnalysis result = AssemblyDependencyMapper.Map(
            CreateEvaluation(),
            graph,
            usage,
            CreateReferenceResolution(),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Assemblies.Count);
        Assert.Equal("First.Package", Assert.Single(
            result.Assemblies[0].Candidates).DependencyId);
        Assert.Equal("Second.Package", Assert.Single(
            result.Assemblies[1].Candidates).DependencyId);
    }

    [Fact]
    public void Map_WithFallbackPackageFolder_MapsInstalledAsset()
    {
        string fallbackFolder = Path.Combine(_temporaryPath, "fallback");
        string assetPath = CreatePackageAsset(
            "fallback.package",
            "Fallback.dll",
            fallbackFolder);
        DependencyNode dependency = CreatePackage(
            "Fallback.Package",
            "fallback.package/1.0.0",
            "Fallback.dll");
        DependencyGraph graph = CreateGraph(
            [dependency],
            [Path.Combine(_temporaryPath, "primary"), fallbackFolder]);

        FrameworkAssemblyMappingAnalysis result = AssemblyDependencyMapper.Map(
            CreateEvaluation(),
            graph,
            CreateUsage([CreateAssembly("Fallback", assetPath, false)]),
            CreateReferenceResolution(),
            TestContext.Current.CancellationToken);

        AssemblyOriginCandidate candidate = Assert.Single(
            Assert.Single(result.Assemblies).Candidates);
        Assert.Equal("Fallback.Package", candidate.DependencyId);
        Assert.Equal(assetPath, candidate.AssetPath);
    }

    [Fact]
    public void Map_WithProjectCompilationReference_UsesProjectPath()
    {
        string projectPath = Path.Combine(_temporaryPath, "Referenced.csproj");
        var project = new DependencyNode(
            "DifferentAssemblyName",
            "1.0.0",
            DependencyType.Project,
            IsDirectDependency: true,
            PackagePath: null,
            ProjectPath: projectPath,
            CreateAssets(["bin/placeholder/DifferentAssemblyName.dll"]));
        DependencyGraph graph = CreateGraph([project]);
        var assembly = new AssemblyUsage(
            "Completely.Different, Version=1.0.0.0",
            "Completely.Different",
            "1.0.0.0",
            Path: null,
            ReferencedProjectPath: projectPath,
            IsUsed: true);

        FrameworkAssemblyMappingAnalysis result = AssemblyDependencyMapper.Map(
            CreateEvaluation(),
            graph,
            CreateUsage([assembly]),
            CreateReferenceResolution(),
            TestContext.Current.CancellationToken);

        AssemblyOriginCandidate candidate = Assert.Single(
            Assert.Single(result.Assemblies).Candidates);
        Assert.Equal(AssemblyOriginKind.Project, candidate.Kind);
        Assert.Equal("DifferentAssemblyName", candidate.DependencyId);
    }

    [Fact]
    public void Map_WithFrameworkAndExplicitReferences_PreservesOrigins()
    {
        string frameworkPath = CreateFile("references/framework/System.Example.dll");
        string explicitPath = CreateFile("references/explicit/Custom.dll");
        string unknownPath = CreateFile("references/unknown/System.NotAFramework.dll");
        ReferenceResolutionAnalysis references = CreateReferenceResolution(
        [
            new ResolvedAssemblyReference(
                frameworkPath,
                ResolvedAssemblyReferenceKind.Framework,
                ProjectPath: null,
                OriginalItemSpec: null),
            new ResolvedAssemblyReference(
                explicitPath,
                ResolvedAssemblyReferenceKind.Explicit,
                ProjectPath: null,
                "Custom")
        ]);

        FrameworkAssemblyMappingAnalysis result = AssemblyDependencyMapper.Map(
            CreateEvaluation(),
            CreateGraph([]),
            CreateUsage(
            [
                CreateAssembly("System.Example", frameworkPath, false),
                CreateAssembly("Custom", explicitPath, true),
                CreateAssembly("System.NotAFramework", unknownPath, false)
            ]),
            references,
            TestContext.Current.CancellationToken);

        Assert.Equal(AssemblyOriginKind.ExplicitReference, Assert.Single(
            result.Assemblies.Single(mapping =>
                mapping.Assembly.Name == "Custom").Candidates).Kind);
        Assert.Equal(AssemblyOriginKind.Framework, Assert.Single(
            result.Assemblies.Single(mapping =>
                mapping.Assembly.Name == "System.Example").Candidates).Kind);
        Assert.Equal(
            AssemblyMappingStatus.Unresolved,
            result.Assemblies.Single(mapping =>
                mapping.Assembly.Name == "System.NotAFramework").Status);
    }

    [Fact]
    public void Map_WithConflictingReliableOrigins_PreservesAmbiguity()
    {
        string assetPath = CreatePackageAsset(
            "ambiguous.package",
            "Ambiguous.dll");
        DependencyGraph graph = CreateGraph(
        [
            CreatePackage(
                "Ambiguous.Package",
                "ambiguous.package/1.0.0",
                "Ambiguous.dll")
        ]);
        ReferenceResolutionAnalysis references = CreateReferenceResolution(
        [
            new ResolvedAssemblyReference(
                assetPath,
                ResolvedAssemblyReferenceKind.Explicit,
                ProjectPath: null,
                "Ambiguous")
        ]);

        AssemblyDependencyMapping mapping = Assert.Single(
            AssemblyDependencyMapper.Map(
                CreateEvaluation(),
                graph,
                CreateUsage([CreateAssembly("Ambiguous", assetPath, true)]),
                references,
                TestContext.Current.CancellationToken).Assemblies);

        Assert.Equal(AssemblyMappingStatus.Ambiguous, mapping.Status);
        Assert.Equal(2, mapping.Candidates.Count);
    }

    [Fact]
    public void Map_WithCancellation_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            AssemblyDependencyMapper.Map(
                CreateEvaluation(),
                CreateGraph([]),
                CreateUsage([]),
                CreateReferenceResolution(),
                cancellation.Token));
    }

    public void Dispose()
    {
        if (Directory.Exists(_temporaryPath))
        {
            Directory.Delete(_temporaryPath, recursive: true);
        }
    }

    private string CreatePackageAsset(
        string packagePath,
        string fileName,
        string? packageFolder = null)
    {
        packageFolder ??= Path.Combine(_temporaryPath, "packages");
        return CreateFile(
            Path.Combine(
                packageFolder,
                packagePath,
                "1.0.0",
                "ref",
                "net10.0",
                fileName),
            rooted: true);
    }

    private string CreateFile(string path, bool rooted = false)
    {
        string fullPath = rooted ? path : Path.Combine(_temporaryPath, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, []);
        return Path.GetFullPath(fullPath);
    }

    private DependencyGraph CreateGraph(
        IReadOnlyList<DependencyNode> dependencies,
        IReadOnlyList<string>? packageFolders = null)
    {
        packageFolders ??= [Path.Combine(_temporaryPath, "packages")];
        return new DependencyGraph(
            "net10.0",
            RuntimeIdentifier: null,
            packageFolders,
            dependencies.ToDictionary(
                dependency => dependency.Id,
                StringComparer.OrdinalIgnoreCase),
            Edges: []);
    }

    private static DependencyNode CreatePackage(
        string id,
        string packagePath,
        string assemblyName)
    {
        return new DependencyNode(
            id,
            "1.0.0",
            DependencyType.Package,
            IsDirectDependency: true,
            packagePath,
            ProjectPath: null,
            CreateAssets([$"ref/net10.0/{assemblyName}"]));
    }

    private static DependencyAssets CreateAssets(
        IReadOnlyList<string> compile)
    {
        return new DependencyAssets(
            compile,
            Runtime: [],
            Native: [],
            Build: [],
            BuildTransitive: [],
            BuildMultiTargeting: [],
            Analyzers: [],
            ContentFiles: [],
            RuntimeTargets: [],
            Resources: [],
            Tools: [],
            HasLibraryInventory: true);
    }

    private static AssemblyUsage CreateAssembly(
        string name,
        string path,
        bool isUsed)
    {
        return new AssemblyUsage(
            $"{name}, Version=1.0.0.0",
            name,
            "1.0.0.0",
            path,
            ReferencedProjectPath: null,
            isUsed);
    }

    private static EvaluatedTargetFramework CreateEvaluation()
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
            ProjectReferences: [],
            AssemblyReferences: [],
            CentralPackageVersions: []);
    }

    private static FrameworkUsageAnalysis CreateUsage(
        IReadOnlyList<AssemblyUsage> assemblies)
    {
        return new FrameworkUsageAnalysis(
            "net10.0",
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null,
            AnalysisStatus.Success,
            assemblies,
            Diagnostics: []);
    }

    private static ReferenceResolutionAnalysis CreateReferenceResolution(
        IReadOnlyList<ResolvedAssemblyReference>? references = null)
    {
        return new ReferenceResolutionAnalysis(
            "net10.0",
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null,
            AnalysisStatus.Success,
            references ?? [],
            Diagnostics: []);
    }
}

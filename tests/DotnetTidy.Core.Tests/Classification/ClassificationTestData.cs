using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;

namespace DotnetTidy.Core.Tests.Classification;

internal static class ClassificationTestData
{
    internal static readonly string ProjectPath = Path.GetFullPath("Root.csproj");

    internal static ProjectDependencyClassificationAnalysis Classify(
        IReadOnlyList<EvaluatedTargetFramework> evaluations,
        IReadOnlyList<DependencyGraph> graphs,
        IReadOnlyList<FrameworkDependencyUsageAnalysis> usage)
    {
        return DependencySafetyClassifier.Classify(
            new EvaluatedProject(ProjectPath, evaluations),
            graphs,
            new ProjectDependencyUsageAnalysis(ProjectPath, usage),
            ignoredDeclarations: null,
            TestContext.Current.CancellationToken);
    }

    internal static EvaluatedTargetFramework CreateEvaluation(
        IReadOnlyList<PackageReference> packageReferences,
        string targetFramework = "net10.0")
    {
        return new EvaluatedTargetFramework(
            targetFramework,
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null,
            AssetsFilePath: string.Empty,
            ManagePackageVersionsCentrally: false,
            CentralPackageTransitivePinningEnabled: false,
            CentralPackageVersionOverrideEnabled: true,
            packageReferences,
            ProjectReferences: [],
            AssemblyReferences: [],
            CentralPackageVersions: []);
    }

    internal static PackageReference CreatePackageReference(
        string id,
        int line = 10)
    {
        return new PackageReference(
            id,
            "1.0.0",
            VersionOverride: null,
            PrivateAssets: null,
            IncludeAssets: null,
            ExcludeAssets: null,
            ProjectPath,
            IsImplicitlyDefined: false,
            new DependencyDeclarationLocation(
                ProjectPath,
                line,
                5,
                id,
                IsImported: false));
    }

    internal static DependencyNode CreateNode(
        string id,
        bool isDirect)
    {
        return new DependencyNode(
            id,
            "1.0.0",
            DependencyType.Package,
            isDirect,
            id.ToLowerInvariant() + "/1.0.0",
            ProjectPath: null,
            new DependencyAssets(
                Compile: [$"ref/net10.0/{id}.dll"],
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
                HasLibraryInventory: true));
    }

    internal static DependencyGraph CreateGraph(
        EvaluatedTargetFramework evaluation,
        IReadOnlyList<DependencyNode> nodes,
        IReadOnlyList<DependencyEdge>? edges = null)
    {
        return new DependencyGraph(
            evaluation.TargetFramework,
            evaluation.RuntimeIdentifier,
            PackageFolders: [],
            nodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase),
            edges ?? []);
    }

    internal static FrameworkDependencyUsageAnalysis CreateFrameworkUsage(
        EvaluatedTargetFramework evaluation,
        IReadOnlyList<DependencyUsage> dependencies,
        AnalysisStatus status = AnalysisStatus.Success)
    {
        return new FrameworkDependencyUsageAnalysis(
            evaluation.TargetFramework,
            evaluation.Configuration,
            evaluation.Platform,
            evaluation.RuntimeIdentifier,
            status,
            dependencies,
            AssemblyMappings: [],
            Diagnostics: []);
    }

    internal static DependencyUsage CreateUsage(
        DependencyNode node,
        DependencyUsageStatus status,
        bool isAssemblyUsed = false)
    {
        AssemblyDependencyMapping[] mappings = isAssemblyUsed
            ?
            [
                new AssemblyDependencyMapping(
                    new AssemblyUsage(
                        $"{node.Id}, Version=1.0.0.0",
                        node.Id,
                        "1.0.0.0",
                        Path: null,
                        ReferencedProjectPath: null,
                        IsUsed: true),
                    AssemblyMappingStatus.Mapped,
                    [
                        new AssemblyOriginCandidate(
                            AssemblyOriginKind.Package,
                            node.Id,
                            node.Version,
                            node.Type,
                            AssetPath: null,
                            ProjectPath: null)
                    ],
                    Diagnostics: [])
            ]
            : [];

        return new DependencyUsage(
            node.Id,
            node.Version,
            node.Type,
            node.IsDirectDependency,
            IsDeclarationOnly: false,
            status,
            node.Assets,
            ProjectReference: null,
            mappings,
            Diagnostics: []);
    }

    internal static void AssertReason(
        DependencyDeclarationClassification declaration,
        DependencyClassificationReasonCode code)
    {
        Assert.Contains(declaration.Reasons, reason => reason.Code == code);
    }
}

using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;

namespace DotnetTidy.Core.Tests.Classification;

public sealed class DependencySafetyClassifierTests
{
    private readonly string _projectPath = Path.GetFullPath("Root.csproj");

    [Fact]
    public void Classify_WithReliablePositiveFromIncompleteAnalysis_ReturnsUsed()
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation(
            [CreatePackageReference("Used.Package")]);
        DependencyNode node = CreateNode("Used.Package", isDirect: true);
        DependencyUsage usage = CreateUsage(
            node,
            DependencyUsageStatus.Unknown,
            isAssemblyUsed: true);

        ProjectDependencyClassificationAnalysis result = Classify(
            [evaluation],
            [CreateGraph(evaluation, [node])],
            [CreateFrameworkUsage(evaluation, [usage], AnalysisStatus.Incomplete)]);

        DependencyDeclarationClassification declaration = Assert.Single(
            result.Declarations);
        Assert.Equal(DependencyClassification.Used, declaration.Classification);
        AssertReason(
            declaration,
            DependencyClassificationReasonCode.CompileTimeAssemblyUsed);
    }

    [Fact]
    public void Classify_WithObservedMsBuildParticipation_ReturnsUsed()
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation(
            [CreatePackageReference("Tooling.Package")]);
        DependencyNode node = CreateNode("Tooling.Package", isDirect: true);
        DependencyUsage usage = CreateUsage(
            node,
            DependencyUsageStatus.NotApplicable) with
        {
            ParticipationEvidence =
            [
                new DependencyParticipationEvidence(
                    DependencyParticipationKind.MsBuildImport,
                    "build/Tooling.Package.targets",
                    "The package asset was imported during MSBuild evaluation.")
            ]
        };

        DependencyDeclarationClassification declaration = Assert.Single(
            Classify(
                [evaluation],
                [CreateGraph(evaluation, [node])],
                [CreateFrameworkUsage(evaluation, [usage])]).Declarations);

        Assert.Equal(DependencyClassification.Used, declaration.Classification);
        AssertReason(
            declaration,
            DependencyClassificationReasonCode.MsBuildParticipationObserved);
    }

    [Fact]
    public void Classify_WithObservedParticipationButIncompleteUsage_RemainsUnknown()
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation(
            [CreatePackageReference("Tooling.Package")]);
        DependencyNode node = CreateNode("Tooling.Package", isDirect: true);
        DependencyUsage usage = CreateUsage(
            node,
            DependencyUsageStatus.Unknown) with
        {
            ParticipationEvidence =
            [
                new DependencyParticipationEvidence(
                    DependencyParticipationKind.MsBuildImport,
                    "build/Tooling.Package.targets",
                    "The package asset was imported during MSBuild evaluation.")
            ]
        };

        DependencyDeclarationClassification declaration = Assert.Single(
            Classify(
                [evaluation],
                [CreateGraph(evaluation, [node])],
                [CreateFrameworkUsage(
                    evaluation,
                    [usage],
                    AnalysisStatus.Incomplete)]).Declarations);

        Assert.Equal(DependencyClassification.Unknown, declaration.Classification);
        AssertReason(
            declaration,
            DependencyClassificationReasonCode.IncompleteAnalysis);
    }

    [Fact]
    public void Classify_WithOnlyKnownPathToUsedTransitiveDependency_ReturnsUsed()
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation(
            [CreatePackageReference("Parent.Package")]);
        DependencyNode parent = CreateNode("Parent.Package", isDirect: true);
        DependencyNode child = CreateNode("Child.Package", isDirect: false);

        ProjectDependencyClassificationAnalysis result = Classify(
            [evaluation],
            [CreateGraph(
                evaluation,
                [parent, child],
                [new DependencyEdge(parent.Id, child.Id, "[1.0.0, )")])],
            [CreateFrameworkUsage(
                evaluation,
                [
                    CreateUsage(parent, DependencyUsageStatus.NotUsed),
                    CreateUsage(child, DependencyUsageStatus.Used, isAssemblyUsed: true)
                ])]);

        DependencyDeclarationClassification declaration = Assert.Single(
            result.Declarations);
        Assert.Equal(DependencyClassification.Used, declaration.Classification);
        AssertReason(
            declaration,
            DependencyClassificationReasonCode.UsedTransitiveDependencyIsOnlyKnownPath);
    }

    [Fact]
    public void Classify_WithAlternativePathsToUsedTransitiveDependency_ReturnsPossiblyUnused()
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation(
        [
            CreatePackageReference("First.Parent", line: 10),
            CreatePackageReference("Second.Parent", line: 11)
        ]);
        DependencyNode first = CreateNode("First.Parent", isDirect: true);
        DependencyNode second = CreateNode("Second.Parent", isDirect: true);
        DependencyNode child = CreateNode("Shared.Child", isDirect: false);

        ProjectDependencyClassificationAnalysis result = Classify(
            [evaluation],
            [CreateGraph(
                evaluation,
                [first, second, child],
                [
                    new DependencyEdge(first.Id, child.Id, "[1.0.0, )"),
                    new DependencyEdge(second.Id, child.Id, "[1.0.0, )")
                ])],
            [CreateFrameworkUsage(
                evaluation,
                [
                    CreateUsage(first, DependencyUsageStatus.NotUsed),
                    CreateUsage(second, DependencyUsageStatus.NotUsed),
                    CreateUsage(child, DependencyUsageStatus.Used, isAssemblyUsed: true)
                ])]);

        Assert.Equal(2, result.Declarations.Count);
        Assert.All(result.Declarations, declaration =>
        {
            Assert.Equal(
                DependencyClassification.PossiblyUnused,
                declaration.Classification);
            AssertReason(
                declaration,
                DependencyClassificationReasonCode.UsedTransitiveDependencyHasAlternativePaths);
        });
    }

    [Fact]
    public void Classify_WithTwoDeclarationsForOneNode_PreservesBothAsUnknown()
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation(
        [
            CreatePackageReference("Duplicate.Package", line: 10),
            CreatePackageReference("Duplicate.Package", line: 20)
        ]);
        DependencyNode node = CreateNode("Duplicate.Package", isDirect: true);

        ProjectDependencyClassificationAnalysis result = Classify(
            [evaluation],
            [CreateGraph(evaluation, [node])],
            [CreateFrameworkUsage(
                evaluation,
                [CreateUsage(
                    node,
                    DependencyUsageStatus.Used,
                    isAssemblyUsed: true)])]);

        Assert.Equal(2, result.Declarations.Count);
        Assert.Equal(2, result.Declarations.Select(item => item.Identity).Distinct().Count());
        Assert.All(result.Declarations, declaration =>
        {
            Assert.Equal(DependencyClassification.Unknown, declaration.Classification);
            AssertReason(
                declaration,
                DependencyClassificationReasonCode.AmbiguousDeclarationIdentity);
            AssertReason(
                declaration,
                DependencyClassificationReasonCode.CompileTimeAssemblyUsed);
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Classify_WithProtectedDeclaration_SeparatesUsageFromModification(
        bool isImplicit,
        bool isImported)
    {
        string definingPath = isImported
            ? Path.GetFullPath(Path.Combine("Imported", "Dependencies.props"))
            : _projectPath;
        var location = new DependencyDeclarationLocation(
            definingPath,
            10,
            5,
            "Protected.Package",
            isImported);
        var reference = new PackageReference(
            "Protected.Package",
            "1.0.0",
            VersionOverride: null,
            PrivateAssets: null,
            IncludeAssets: null,
            ExcludeAssets: null,
            definingPath,
            isImplicit,
            location);
        EvaluatedTargetFramework evaluation = CreateEvaluation([reference]);
        DependencyNode node = CreateNode("Protected.Package", isDirect: true);

        DependencyDeclarationClassification declaration = Assert.Single(
            Classify(
                [evaluation],
                [CreateGraph(evaluation, [node])],
                [CreateFrameworkUsage(
                    evaluation,
                    [CreateUsage(node, DependencyUsageStatus.NotUsed)])])
            .Declarations);

        Assert.Equal(
            DependencyClassification.PossiblyUnused,
            declaration.Classification);
        Assert.False(declaration.IsModificationAllowed);
        AssertReason(
            declaration,
            isImplicit
                ? DependencyClassificationReasonCode.ImplicitDeclaration
                : DependencyClassificationReasonCode.ImportedDeclaration);
    }

    [Fact]
    public void Classify_WithFavorableStaticEvidence_NeverReturnsSafeToRemove()
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation(
            [CreatePackageReference("Unused.Package")]);
        DependencyNode node = CreateNode("Unused.Package", isDirect: true);

        ProjectDependencyClassificationAnalysis result = Classify(
            [evaluation],
            [CreateGraph(evaluation, [node])],
            [CreateFrameworkUsage(
                evaluation,
                [CreateUsage(node, DependencyUsageStatus.NotUsed)])]);

        Assert.DoesNotContain(
            result.Contexts,
            item => item.Classification == DependencyClassification.SafeToRemove);
        DependencyDeclarationClassification declaration = Assert.Single(
            result.Declarations);
        Assert.Equal(
            DependencyClassification.PossiblyUnused,
            declaration.Classification);
        AssertReason(
            declaration,
            DependencyClassificationReasonCode.NoStaticSafeRemovalPolicy);
    }

    [Fact]
    public void Classify_WithExactIgnoredDeclaration_ReturnsIgnoredOnlyForThatDeclaration()
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation(
            [CreatePackageReference("Ignored.Package")]);
        DependencyNode node = CreateNode("Ignored.Package", isDirect: true);
        DependencyGraph graph = CreateGraph(evaluation, [node]);
        FrameworkDependencyUsageAnalysis usage = CreateFrameworkUsage(
            evaluation,
            [CreateUsage(node, DependencyUsageStatus.NotUsed)]);
        ProjectDependencyClassificationAnalysis initial = Classify(
            [evaluation],
            [graph],
            [usage]);
        DependencyDeclarationIdentity identity = Assert.Single(
            initial.Declarations).Identity;

        ProjectDependencyClassificationAnalysis ignored =
            DependencySafetyClassifier.Classify(
                new EvaluatedProject(_projectPath, [evaluation]),
                [graph],
                new ProjectDependencyUsageAnalysis(_projectPath, [usage]),
                new HashSet<DependencyDeclarationIdentity> { identity },
                TestContext.Current.CancellationToken);

        DependencyDeclarationClassification declaration = Assert.Single(
            ignored.Declarations);
        Assert.Equal(DependencyClassification.Ignored, declaration.Classification);
        AssertReason(
            declaration,
            DependencyClassificationReasonCode.ExplicitlyIgnored);
    }

    [Fact]
    public void Classify_WithReferenceOutputAssemblyDisabled_ReturnsPossiblyUnusedButBlocked()
    {
        string referencedPath = Path.GetFullPath("BuildTools.csproj");
        var reference = new ProjectReference(
            referencedPath,
            _projectPath,
            ReferenceOutputAssembly: false,
            IncludeAssets: null,
            ExcludeAssets: null,
            PrivateAssets: "all",
            DeclarationLocation: new DependencyDeclarationLocation(
                _projectPath,
                12,
                5,
                "BuildTools.csproj",
                IsImported: false));
        EvaluatedTargetFramework evaluation = new(
            "net10.0",
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null,
            AssetsFilePath: string.Empty,
            ManagePackageVersionsCentrally: false,
            CentralPackageTransitivePinningEnabled: false,
            CentralPackageVersionOverrideEnabled: true,
            PackageReferences: [],
            ProjectReferences: [reference],
            AssemblyReferences: [],
            CentralPackageVersions: []);
        var usage = new DependencyUsage(
            referencedPath,
            Version: null,
            Type: DependencyType.Project,
            IsDirectDependency: true,
            IsDeclarationOnly: true,
            DependencyUsageStatus.NotApplicable,
            Assets: null,
            reference,
            Assemblies: [],
            Diagnostics: []);

        DependencyDeclarationClassification declaration = Assert.Single(
            Classify(
                [evaluation],
                [CreateGraph(evaluation, [])],
                [CreateFrameworkUsage(evaluation, [usage])]).Declarations);

        Assert.Equal(
            DependencyClassification.PossiblyUnused,
            declaration.Classification);
        AssertReason(
            declaration,
            DependencyClassificationReasonCode.ReferenceOutputAssemblyDisabled);
        AssertReason(
            declaration,
            DependencyClassificationReasonCode.NoStaticSafeRemovalPolicy);
    }

    [Fact]
    public void Classify_WithNonCompileAssets_RecordsEverySafetyConsideration()
    {
        EvaluatedTargetFramework evaluation = CreateEvaluation(
            [CreatePackageReference("Asset.Package")]);
        DependencyNode node = CreateNode("Asset.Package", isDirect: true) with
        {
            Assets = new DependencyAssets(
                Compile: [],
                Runtime: ["lib/net10.0/Asset.dll"],
                Native: ["runtimes/win-x64/native/asset.dll"],
                Build: ["build/Asset.props"],
                BuildTransitive: ["buildTransitive/Asset.targets"],
                BuildMultiTargeting: ["buildMultiTargeting/Asset.props"],
                Analyzers: ["analyzers/dotnet/cs/Asset.dll"],
                ContentFiles: ["contentFiles/any/any/config.json"],
                RuntimeTargets: ["runtimes/win-x64/lib/net10.0/Asset.dll"],
                Resources: ["lib/net10.0/fr/Asset.resources.dll"],
                Tools: ["tools/net10.0/Asset.Tool.dll"],
                HasLibraryInventory: true,
                SyntheticRuntimeAssets: ["lib/net10.0/Asset.dll"])
        };

        DependencyDeclarationClassification declaration = Assert.Single(
            Classify(
                [evaluation],
                [CreateGraph(evaluation, [node])],
                [CreateFrameworkUsage(
                    evaluation,
                    [CreateUsage(node, DependencyUsageStatus.NotApplicable)])])
            .Declarations);

        Assert.Equal(
            DependencyClassification.PossiblyUnused,
            declaration.Classification);
        DependencyClassificationReasonCode[] expected =
        [
            DependencyClassificationReasonCode.RuntimeAssetsPresent,
            DependencyClassificationReasonCode.NativeAssetsPresent,
            DependencyClassificationReasonCode.BuildAssetsPresent,
            DependencyClassificationReasonCode.BuildTransitiveAssetsPresent,
            DependencyClassificationReasonCode.BuildMultiTargetingAssetsPresent,
            DependencyClassificationReasonCode.AnalyzerOrSourceGeneratorAssetsPresent,
            DependencyClassificationReasonCode.ContentFilesPresent,
            DependencyClassificationReasonCode.RuntimeTargetsPresent,
            DependencyClassificationReasonCode.ResourceAssetsPresent,
            DependencyClassificationReasonCode.ToolAssetsPresent
        ];
        Assert.All(expected, code => AssertReason(declaration, code));
        DependencyClassificationReason runtimeReason = Assert.Single(
            declaration.Reasons,
            reason => reason.Code == DependencyClassificationReasonCode.RuntimeAssetsPresent);
        Assert.Equal("Synthetic project-reference asset", Assert.Single(runtimeReason.Evidence).Kind);
    }

    [Fact]
    public void Classify_WithUsedAndUnknownContexts_UsedTakesPrecedence()
    {
        EvaluatedTargetFramework netNine = CreateEvaluation(
            [CreatePackageReference("Context.Package")],
            "net9.0");
        EvaluatedTargetFramework netTen = CreateEvaluation(
            [CreatePackageReference("Context.Package")],
            "net10.0");
        DependencyNode netNineNode = CreateNode("Context.Package", isDirect: true);
        DependencyNode netTenNode = CreateNode("Context.Package", isDirect: true);

        DependencyDeclarationClassification declaration = Assert.Single(
            Classify(
                [netNine, netTen],
                [
                    CreateGraph(netNine, [netNineNode]),
                    CreateGraph(netTen, [netTenNode])
                ],
                [
                    CreateFrameworkUsage(
                        netNine,
                        [CreateUsage(
                            netNineNode,
                            DependencyUsageStatus.Unknown)],
                        AnalysisStatus.Incomplete),
                    CreateFrameworkUsage(
                        netTen,
                        [CreateUsage(
                            netTenNode,
                            DependencyUsageStatus.Used,
                            isAssemblyUsed: true)])
                ]).Declarations);

        Assert.Equal(DependencyClassification.Used, declaration.Classification);
        Assert.Equal(2, declaration.Contexts.Count);
    }

    [Fact]
    public void Classify_WithCancellation_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            DependencySafetyClassifier.Classify(
                new EvaluatedProject(_projectPath, []),
                graphs: [],
                new ProjectDependencyUsageAnalysis(_projectPath, []),
                ignoredDeclarations: null,
                cancellation.Token));
    }

    private ProjectDependencyClassificationAnalysis Classify(
        IReadOnlyList<EvaluatedTargetFramework> evaluations,
        IReadOnlyList<DependencyGraph> graphs,
        IReadOnlyList<FrameworkDependencyUsageAnalysis> usage)
    {
        return DependencySafetyClassifier.Classify(
            new EvaluatedProject(_projectPath, evaluations),
            graphs,
            new ProjectDependencyUsageAnalysis(_projectPath, usage),
            ignoredDeclarations: null,
            TestContext.Current.CancellationToken);
    }

    private static EvaluatedTargetFramework CreateEvaluation(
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

    private PackageReference CreatePackageReference(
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
            _projectPath,
            IsImplicitlyDefined: false,
            new DependencyDeclarationLocation(
                _projectPath,
                line,
                5,
                id,
                IsImported: false));
    }

    private static DependencyNode CreateNode(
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

    private static DependencyGraph CreateGraph(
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

    private static FrameworkDependencyUsageAnalysis CreateFrameworkUsage(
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

    private static DependencyUsage CreateUsage(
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

    private static void AssertReason(
        DependencyDeclarationClassification declaration,
        DependencyClassificationReasonCode code)
    {
        Assert.Contains(declaration.Reasons, reason => reason.Code == code);
    }
}

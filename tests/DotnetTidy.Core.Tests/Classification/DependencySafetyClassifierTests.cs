using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using static DotnetTidy.Core.Tests.Classification.ClassificationTestData;

namespace DotnetTidy.Core.Tests.Classification;

public sealed class DependencySafetyClassifierTests
{
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("/absolute/file")]
    [InlineData("C:/absolute/file")]
    [InlineData("C:relative")]
    [InlineData(@"\\server\share\file")]
    [InlineData("/bad\0file")]
    [InlineData("bad\nfile")]
    [InlineData("\u001b[31m")]
    [InlineData("dir/../file")]
    [InlineData("./file")]
    [InlineData("dir//file")]
    [InlineData(@"ref\net10.0\Example.dll")]
    public void Classify_UnsupportedInventoryCannotHideAdditionalFiles(string invalid)
    {
        var evaluation = CreateEvaluation([CreatePackageReference("Example")]);
        var original = CreateNode("Example", isDirect: true);
        string[] files = [invalid, "tools/z.dat", "tools/[a].dat", invalid, original.Assets.Compile[0]];
        foreach (string[] order in new[] { files, files.Reverse().ToArray() })
        {
            var node = original with { Assets = original.Assets with { RestoredPackageFiles = order } };
            var result = Classify([evaluation], [CreateGraph(evaluation, [node])],
                [CreateFrameworkUsage(evaluation, [CreateUsage(node, DependencyUsageStatus.NotUsed)])]);
            Assert.Empty(result.Diagnostics);
            var declaration = Assert.Single(result.Declarations);
            Assert.Equal(DependencyClassification.PossiblyUnused, declaration.Classification);
            Assert.True(declaration.IsModificationAllowed);
            var malformed = Assert.Single(declaration.Reasons, reason =>
                reason.Code == DependencyClassificationReasonCode.UnsupportedPackageFilePath);
            Assert.Equal(DependencyClassificationReasonKind.Blocking, malformed.Kind);
            Assert.Equal(string.IsNullOrWhiteSpace(invalid) ? "<empty or whitespace-only entry>" : invalid,
                Assert.Single(malformed.Evidence).Value);
            var additional = Assert.Single(declaration.Reasons, reason =>
                reason.Code == DependencyClassificationReasonCode.AdditionalPackageFiles);
            Assert.Equal("tools/[a].dat", Assert.Single(additional.Evidence).Value);
            Assert.Contains(invalid, node.Assets.RestoredPackageFiles!);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Classify_RestoreBlockersPreserveCompileNonUse(bool hasFiles)
    {
        var evaluation = CreateEvaluation([CreatePackageReference("Example")]);
        var node = CreateNode("Example", isDirect: true);
        node = node with
        {
            Assets = node.Assets with
            {
                RestoredPackageFiles = hasFiles ? ["z.dat", "ref/net10.0/Example.dll", "a.dat"] : null
            }
        };
        var result = Classify([evaluation], [CreateGraph(evaluation, [node])],
            [CreateFrameworkUsage(evaluation, [CreateUsage(node, DependencyUsageStatus.NotUsed)])]);

        var declaration = Assert.Single(result.Declarations);
        Assert.Equal(DependencyClassification.PossiblyUnused, declaration.Classification);
        Assert.True(declaration.IsModificationAllowed);
        Assert.Contains(declaration.Reasons, reason => reason.Code == DependencyClassificationReasonCode.NoCompileTimeAssemblyUsed);
        var expected = hasFiles ? DependencyClassificationReasonCode.AdditionalPackageFiles
            : DependencyClassificationReasonCode.RestoredPackageFilesUnavailable;
        var blocker = Assert.Single(declaration.Reasons, reason => reason.Code == expected);
        Assert.Equal(DependencyClassificationReasonKind.Blocking, blocker.Kind);
        if (hasFiles)
        {
            Assert.Equal("a.dat", Assert.Single(blocker.Evidence).Value);
        }
        else
        {
            Assert.Empty(blocker.Evidence);
        }
    }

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Classify_IncompleteFrameworkOnlyPreservesIndependentCompileEvidence(bool compiled)
    {
        var evaluation = CreateEvaluation([CreatePackageReference("Tool")]);
        var node = CreateNode("Tool", isDirect: true);
        var usage = CreateUsage(node, DependencyUsageStatus.NotApplicable, compiled) with
        {
            ParticipationEvidence = [new(DependencyParticipationKind.MsBuildImport, "build/Tool.props", "Imported.")]
        };
        var result = Classify([evaluation], [CreateGraph(evaluation, [node])],
            [CreateFrameworkUsage(evaluation, [usage], AnalysisStatus.Incomplete)]);
        Assert.Equal(compiled ? DependencyClassification.Used : DependencyClassification.Unknown,
            Assert.Single(result.Declarations).Classification);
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
            : ProjectPath;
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
                new EvaluatedProject(ProjectPath, [evaluation]),
                [graph],
                new ProjectDependencyUsageAnalysis(ProjectPath, [usage]),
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
            ProjectPath,
            ReferenceOutputAssembly: false,
            IncludeAssets: null,
            ExcludeAssets: null,
            PrivateAssets: "all",
            DeclarationLocation: new DependencyDeclarationLocation(
                ProjectPath,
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
                RuntimeTargets: [new("runtimes/win-x64/lib/net10.0/Asset.dll", "win-x64", "runtime")],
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
                new EvaluatedProject(ProjectPath, []),
                graphs: [],
                new ProjectDependencyUsageAnalysis(ProjectPath, []),
                ignoredDeclarations: null,
                cancellation.Token));
    }
}

using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using static DotnetTidy.Core.Tests.Classification.ClassificationTestData;

namespace DotnetTidy.Core.Tests.Classification;

public sealed class ToolingClassificationTests
{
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

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    public void Classify_OuterImportRequiresUniqueDeclarationAndCompleteEvidence(
        bool duplicate, bool incomplete, bool failed)
    {
        const string Asset = "buildMultiTargeting/Outer.props";
        var reference = CreatePackageReference("Outer");
        var evaluation = CreateEvaluation([reference]);
        var node = CreateNode("Outer", isDirect: true);
        node = node with { Assets = node.Assets with { BuildMultiTargeting = [Asset] } };
        string folder = Path.GetFullPath("packages");
        var graph = CreateGraph(evaluation, [node]) with { PackageFolders = [folder] };
        var outer = new EvaluatedOuterBuild(
            duplicate ? [reference, CreatePackageReference("Outer", line: 12)] : [reference],
            [Path.Combine(folder, "outer/1.0.0", Asset)]);
        var usage = CreateFrameworkUsage(evaluation,
            [CreateUsage(node, incomplete ? DependencyUsageStatus.Unknown : DependencyUsageStatus.NotApplicable)],
            duplicate ? AnalysisStatus.Success : failed ? AnalysisStatus.Failed : AnalysisStatus.Incomplete);

        var result = DependencySafetyClassifier.Classify(
            new EvaluatedProject(ProjectPath, [evaluation], outer), [graph],
            new ProjectDependencyUsageAnalysis(ProjectPath, [usage]),
            ct: TestContext.Current.CancellationToken);

        var declaration = Assert.Single(result.Declarations);
        Assert.Equal(DependencyClassification.Unknown, declaration.Classification);
        if (duplicate)
        {
            Assert.Contains(result.Diagnostics, item => item.Id == "DTU2015");
        }
        Assert.DoesNotContain(declaration.Reasons, reason =>
            reason.Code == DependencyClassificationReasonCode.OuterBuildImportObserved);
    }

    [Theory]
    [InlineData("exclusive")]
    [InlineData("alternative")]
    [InlineData("different")]
    [InlineData("conditional")]
    [InlineData("excludedAsset")]
    [InlineData("missingGraph")]
    [InlineData("incomplete")]
    [InlineData("failed")]
    [InlineData("conflict")]
    [InlineData("missingPath")]
    [InlineData("version")]
    public void Classify_OuterToolingRequiresStableExclusiveOwner(string scenario)
    {
        const string Asset = "buildMultiTargeting/Leaf.props";
        string folder = Path.GetFullPath("packages");
        var references = new[] { CreatePackageReference("First"), CreatePackageReference("Second", 11) };
        var outer = new EvaluatedOuterBuild(references, [Path.Combine(folder, "leaf/1.0.0", Asset)]);
        var evaluations = new[] { CreateEvaluation(references), CreateEvaluation(references, "netstandard2.1") };
        List<DependencyGraph> graphs = [];
        List<FrameworkDependencyUsageAnalysis> usages = [];
        foreach (var evaluation in evaluations)
        {
            bool second = evaluation == evaluations[1];
            var first = CreateNode("First", true);
            var other = CreateNode("Second", true);
            var leaf = CreateNode("Leaf", false);
            leaf = leaf with { Assets = leaf.Assets with { BuildMultiTargeting = [Asset] } };
            List<DependencyNode> nodes = [first, other, leaf];
            List<DependencyEdge> edges = [new(second && scenario == "different" ? "Second" : "First", "Leaf", "1.0.0")];
            if (scenario == "alternative")
            {
                edges.Add(new("Second", "Leaf", "1.0.0"));
            }
            if (scenario == "conflict")
            {
                nodes.Add(leaf with { Id = "Collision" });
            }
            if (scenario == "missingPath")
            {
                nodes[2] = leaf with { PackagePath = null };
            }
            if (second && scenario == "version")
            {
                nodes[2] = leaf with { Version = "2.0.0", PackagePath = "leaf/2.0.0" };
            }
            if (second && scenario == "excludedAsset")
            {
                nodes[2] = leaf with { Assets = leaf.Assets with { BuildMultiTargeting = [] } };
            }
            if (second && scenario == "conditional")
            {
                nodes.Remove(leaf);
                edges.Clear();
            }
            if (!second || scenario != "missingGraph")
            {
                graphs.Add(CreateGraph(evaluation, nodes, edges) with { PackageFolders = [folder] });
            }
            usages.Add(CreateFrameworkUsage(evaluation,
                [.. nodes.Select(node => CreateUsage(node, DependencyUsageStatus.NotApplicable))],
                second && scenario == "incomplete" ? AnalysisStatus.Incomplete :
                second && scenario == "failed" ? AnalysisStatus.Failed : AnalysisStatus.Success));
        }

        var result = DependencySafetyClassifier.Classify(
            new EvaluatedProject(ProjectPath, evaluations, outer), graphs,
            new ProjectDependencyUsageAnalysis(ProjectPath, usages), ct: TestContext.Current.CancellationToken);

        var root = Assert.Single(result.Declarations, item => item.Id == "First");
        if (scenario == "exclusive")
        {
            Assert.Equal(DependencyClassification.Used, root.Classification);
            Assert.Single(root.Reasons, reason => reason.Code == DependencyClassificationReasonCode.OuterBuildImportObserved);
        }
        else
        {
            Assert.DoesNotContain(result.Declarations, item => item.Classification == DependencyClassification.Used);
        }

        if (scenario is "conflict" or "missingPath" or "version")
        {
            Assert.Equal(DependencyClassification.Unknown, root.Classification);
            Assert.Contains(result.Diagnostics, item => item.Id == "DTU2015");
            AssertReason(root, DependencyClassificationReasonCode.OuterBuildImportUnresolved);
            Assert.Equal(DependencyClassification.PossiblyUnused,
                Assert.Single(result.Declarations, item => item.Id == "Second").Classification);
        }

        Assert.DoesNotContain(result.Contexts.SelectMany(item => item.Reasons),
            reason => reason.Code == DependencyClassificationReasonCode.OuterBuildImportObserved);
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Classify_OnlyReliableGeneratorDiscoveryIsAGraphWitness(bool discovered, bool incomplete)
    {
        var evaluation = CreateEvaluation([CreatePackageReference("Root")]);
        var parent = CreateNode("Root", isDirect: true);
        var child = CreateNode("Child", isDirect: false);
        var registration = new DependencyParticipationEvidence(
            DependencyParticipationKind.AnalyzerReference, "analyzers/tool.dll", "Observed reference.");
        var generator = new DependencyParticipationEvidence(
            DependencyParticipationKind.SourceGenerator, registration.AssetPath, "Discovered generator.");
        var childUsage = CreateUsage(child,
            incomplete ? DependencyUsageStatus.Unknown : DependencyUsageStatus.NotApplicable) with
        {
            ParticipationEvidence = discovered ? [registration, generator] : [registration]
        };
        var graph = CreateGraph(evaluation, [parent, child],
            [new DependencyEdge(parent.Id, child.Id, "[1.0.0, )")]);
        var usage = CreateFrameworkUsage(evaluation,
            [CreateUsage(parent, DependencyUsageStatus.NotUsed), childUsage],
            incomplete ? AnalysisStatus.Incomplete : AnalysisStatus.Success);

        var result = Classify([evaluation], [graph], [usage]);

        var root = Assert.Single(result.Declarations);
        bool hasWitness = discovered && !incomplete;
        Assert.Equal(hasWitness ? DependencyClassification.Used :
            DependencyClassification.PossiblyUnused, root.Classification);
        Assert.Equal(hasWitness, root.Reasons.Any(reason =>
            reason.Code == DependencyClassificationReasonCode.UsedTransitiveDependencyIsOnlyKnownPath));
        var tool = Assert.Single(result.Contexts, item => item.Id == child.Id);
        Assert.Contains(tool.Reasons, reason =>
            reason.Code == DependencyClassificationReasonCode.AnalyzerReferenceRegistered &&
            reason.Kind == DependencyClassificationReasonKind.Informational);
        Assert.Equal(incomplete ? DependencyClassification.Unknown :
            discovered ? DependencyClassification.Used : DependencyClassification.PossiblyUnused,
            tool.Classification);
        Assert.DoesNotContain(result.Contexts, item => item.Classification == DependencyClassification.SafeToRemove);
    }
}

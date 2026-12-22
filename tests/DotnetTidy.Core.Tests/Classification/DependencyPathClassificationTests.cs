using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using static DotnetTidy.Core.Tests.Classification.ClassificationTestData;

namespace DotnetTidy.Core.Tests.Classification;

public sealed class DependencyPathClassificationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Classify_RuntimeRequestExplainsTransitivePathsWithoutPromotingRoots(bool alternative)
    {
        var roots = alternative ? new[] { CreateNode("First", true), CreateNode("Second", true) }
            : [CreateNode("First", true)];
        var evaluation = CreateEvaluation([.. roots.Select((root, index) => CreatePackageReference(root.Id, index + 10))]);
        var child = CreateNode("Child", false);
        var graph = CreateGraph(evaluation, [.. roots, child],
            [.. roots.Select(root => new DependencyEdge(root.Id, child.Id, "1.0.0"))]);
        var usage = CreateUsage(child, DependencyUsageStatus.NotApplicable) with
        {
            RuntimeUsage = [new(RuntimeUsageKind.PInvoke, "probe", "Consumer.cs", "DllImport",
                new("runtimes/win/native/probe.dll", "native", "win", true))]
        };
        var result = Classify([evaluation], [graph], [CreateFrameworkUsage(evaluation,
            [.. roots.Select(root => CreateUsage(root, DependencyUsageStatus.NotApplicable)), usage])]);

        Assert.Equal(roots.Length, result.Declarations.Count);
        Assert.All(result.Declarations, declaration =>
        {
            Assert.Equal(DependencyClassification.PossiblyUnused, declaration.Classification);
            var reason = Assert.Single(declaration.Reasons, item =>
                item.Code == DependencyClassificationReasonCode.TransitiveRuntimeLoadRequestMatched);
            Assert.Contains(alternative ? "Alternative direct paths" : "Only known direct path", reason.Message);
            Assert.Contains(reason.Evidence, item => item.Value == "runtimes/win/native/probe.dll");
        });
    }

    [Fact]
    public void Classify_DirectRuntimeChildAndSharedDescendantExplainEachPathOnce()
    {
        var left = CreateNode("Left", true);
        var right = CreateNode("Right", true);
        var child = CreateNode("Child", true);
        var leaf = CreateNode("Leaf", false);
        var evaluation = CreateEvaluation([CreatePackageReference("Left"), CreatePackageReference("Right", 11),
            CreatePackageReference("Child", 12)]);
        var graph = CreateGraph(evaluation, [left, right, child, leaf],
            [new("Left", "Child", "1.0"), new("Right", "Child", "1.0"),
             new("Left", "Leaf", "1.0"), new("Child", "Leaf", "1.0")]);
        var result = Classify([evaluation], [graph], [CreateFrameworkUsage(evaluation,
            [CreateUsage(left, DependencyUsageStatus.NotApplicable), CreateUsage(right, DependencyUsageStatus.NotApplicable),
             RuntimeChild(child), RuntimeChild(leaf)])]);

        Assert.Equal(3, result.Declarations.Count);
        Assert.All(result.Declarations, declaration =>
        {
            Assert.Equal(DependencyClassification.PossiblyUnused, declaration.Classification);
            var paths = declaration.Reasons.Where(reason =>
                reason.Code == DependencyClassificationReasonCode.TransitiveRuntimeLoadRequestMatched).ToArray();
            Assert.Equal(declaration.Id == "Child" ? 1 : 2, paths.Length);
            Assert.All(paths, reason => Assert.Contains("Alternative direct paths", reason.Message));
            Assert.Contains(paths, reason => reason.Message.Contains("'Leaf'", StringComparison.Ordinal));
            Assert.Equal(declaration.Id != "Child", paths.Any(reason => reason.Message.Contains("'Child'", StringComparison.Ordinal)));
            Assert.Equal(declaration.Id == "Child", declaration.Reasons.Any(reason =>
                reason.Code == DependencyClassificationReasonCode.RuntimeLoadRequestMatched));
        });

        static DependencyUsage RuntimeChild(DependencyNode node) =>
            CreateUsage(node, DependencyUsageStatus.NotApplicable) with
            {
                RuntimeUsage = [new(RuntimeUsageKind.PInvoke, node.Id, "Consumer.cs", "DllImport",
                    new($"runtimes/win/native/{node.Id}.dll", "native", "win", true))]
            };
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
    public void Classify_ConditionalRuntimeDeclarationKeepsEvidenceInApplicableContext()
    {
        var node = CreateNode("Conditional", true);
        var windows = CreateEvaluation([CreatePackageReference(node.Id)]) with { RuntimeIdentifier = "win-x64" };
        var linux = CreateEvaluation([]) with { RuntimeIdentifier = "linux-x64" };
        var earlier = CreateEvaluation([], "net9.0") with { RuntimeIdentifier = "win-x64" };
        var usage = CreateUsage(node, DependencyUsageStatus.NotApplicable) with
        {
            RuntimeUsage = [new(RuntimeUsageKind.PInvoke, "probe", "Consumer.cs", "DllImport",
                new("runtimes/win/native/probe.dll", "native", "win-x64", false))]
        };
        var result = Classify([windows, linux, earlier],
            [CreateGraph(windows, [node]), CreateGraph(linux, []), CreateGraph(earlier, [])],
            [CreateFrameworkUsage(windows, [usage]), CreateFrameworkUsage(linux, []), CreateFrameworkUsage(earlier, [])]);
        var declaration = Assert.Single(result.Declarations);
        Assert.Equal(DependencyClassification.PossiblyUnused, declaration.Classification);
        Assert.Equal(3, declaration.Contexts.Count);
        var matched = Assert.Single(declaration.Contexts, context => context.Reasons.Any(reason =>
            reason.Code == DependencyClassificationReasonCode.RuntimeLoadRequestMatched));
        Assert.Equal("net10.0", matched.Context.TargetFramework);
        Assert.Equal("win-x64", matched.Context.RuntimeIdentifier);
        Assert.All(declaration.Contexts.Where(context => context != matched),
            context => Assert.Equal(DependencyPresence.Absent, context.Presence));
    }
}

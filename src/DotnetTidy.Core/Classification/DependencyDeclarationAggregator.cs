using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Evaluation;
using static DotnetTidy.Core.Classification.DependencyClassificationReasonFactory;

namespace DotnetTidy.Core.Classification;

internal static class DependencyDeclarationAggregator
{
    public static DependencyDeclarationClassification[] Aggregate(
        EvaluatedProject project,
        IReadOnlyList<ContextDependencyDeclarations> declarationsByContext,
        IReadOnlyList<ContextDependencyClassification> contextResults,
        CancellationToken ct)
    {
        IOrderedEnumerable<IGrouping<
            DependencyDeclarationIdentity,
            DependencyDeclaration>> declarations = declarationsByContext
                .SelectMany(item => item.Declarations)
                .GroupBy(declaration => declaration.Identity)
                .OrderBy(
                    group => group.Key.CanonicalDefiningFilePath,
                    StringComparer.Ordinal)
                .ThenBy(group => group.Key.SourceLine)
                .ThenBy(group => group.Key.SourceColumn)
                .ThenBy(
                    group => group.Key.CanonicalDependencyId,
                    StringComparer.Ordinal)
                .ThenBy(group => group.Key.Occurrence);
        List<DependencyDeclarationClassification> results = [];

        foreach (IGrouping<
                     DependencyDeclarationIdentity,
                     DependencyDeclaration> group in declarations)
        {
            ct.ThrowIfCancellationRequested();
            DependencyDeclaration declaration = group.First();
            List<ContextDependencyClassification> declarationContexts =
                contextResults
                    .Where(result => result.DeclarationIdentity == group.Key)
                    .ToList();

            AddAbsentContexts(
                project,
                declaration,
                group.Key,
                declarationContexts);

            ContextDependencyClassification[] orderedContexts = [..
                declarationContexts
                    .OrderBy(
                        result => result.Context.TargetFramework,
                        StringComparer.Ordinal)
                    .ThenBy(
                        result => result.Context.Configuration,
                        StringComparer.Ordinal)
                    .ThenBy(
                        result => result.Context.Platform,
                        StringComparer.Ordinal)
                    .ThenBy(
                        result => result.Context.RuntimeIdentifier,
                        StringComparer.Ordinal)];
            DependencyClassificationReason[] reasons = [.. orderedContexts
                .SelectMany(result => result.Reasons)
                .Distinct()
                .OrderBy(reason => reason.Code)
                .ThenBy(reason => reason.Message, StringComparer.Ordinal)];

            results.Add(new DependencyDeclarationClassification(
                group.Key,
                declaration.Id,
                AggregateClassification(orderedContexts),
                orderedContexts
                    .Where(result =>
                        result.Presence == DependencyPresence.Present)
                    .All(result => result.IsModificationAllowed),
                orderedContexts,
                reasons,
                declaration.Location?.FilePath));
        }

        return [.. results];
    }

    private static void AddAbsentContexts(
        EvaluatedProject project,
        DependencyDeclaration declaration,
        DependencyDeclarationIdentity identity,
        List<ContextDependencyClassification> declarationContexts)
    {
        foreach (EvaluatedTargetFramework evaluation in project.TargetFrameworks)
        {
            EvaluationContextIdentity context =
                DependencySafetyClassifier.CreateContext(evaluation);

            if (declarationContexts.Any(result => result.Context == context))
            {
                continue;
            }

            declarationContexts.Add(new ContextDependencyClassification(
                context,
                declaration.Id,
                Version: null,
                declaration.Type,
                IsDirectDependency: true,
                identity,
                DependencyPresence.Absent,
                Classification: null,
                IsModificationAllowed: false,
                Reasons:
                [
                    Create(
                        DependencyClassificationReasonCode.DeclarationNotPresentInContext,
                        DependencyClassificationReasonKind.Informational,
                        "The declaration is not present in this evaluated context.")
                ]));
        }
    }

    private static DependencyClassification AggregateClassification(
        IReadOnlyList<ContextDependencyClassification> contexts)
    {
        DependencyClassification[] classifications = [.. contexts
            .Where(result => result.Presence == DependencyPresence.Present)
            .Select(result => result.Classification!.Value)];

        if (classifications.Length == 0)
        {
            return DependencyClassification.Unknown;
        }

        if (classifications.All(value =>
                value == DependencyClassification.Ignored))
        {
            return DependencyClassification.Ignored;
        }

        if (classifications.Contains(DependencyClassification.Used))
        {
            return DependencyClassification.Used;
        }

        if (classifications.Contains(DependencyClassification.Unknown) ||
            classifications.Contains(DependencyClassification.Ignored))
        {
            return DependencyClassification.Unknown;
        }

        // The initial static policy deliberately has no safe-removal rule.
        return DependencyClassification.PossiblyUnused;
    }
}

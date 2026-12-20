using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using static DotnetTidy.Core.Classification.DependencyClassificationReasonFactory;

namespace DotnetTidy.Core.Classification;

internal static class DependencySafetyClassifier
{
    public static ProjectDependencyClassificationAnalysis Classify(
        EvaluatedProject project,
        IReadOnlyList<DependencyGraph> graphs,
        ProjectDependencyUsageAnalysis usageAnalysis,
        IReadOnlySet<DependencyDeclarationIdentity>? ignoredDeclarations = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        List<ContextDependencyClassification> contexts = [];
        List<ContextDependencyDeclarations> declarationsByContext = [];
        List<DependencyGraphIndex> indexes = [];
        bool authoritative = true;

        foreach (EvaluatedTargetFramework evaluation in project.TargetFrameworks)
        {
            ct.ThrowIfCancellationRequested();
            EvaluationContextIdentity context = CreateContext(evaluation);
            DependencyDeclaration[] declarations =
                DependencyDeclarationFactory.Create(evaluation);
            declarationsByContext.Add(new ContextDependencyDeclarations(
                context,
                declarations));

            DependencyGraph[] matchingGraphs = [.. graphs.Where(graph =>
                MatchesGraphContext(evaluation, graph))];
            FrameworkDependencyUsageAnalysis[] matchingUsage = [..
                usageAnalysis.Frameworks.Where(usage =>
                    MatchesContext(evaluation, usage))];

            if (matchingGraphs.Length != 1 || matchingUsage.Length != 1)
            {
                DependencyClassificationReason reason =
                    CreateUnavailableContextReason(
                        matchingGraphs.Length,
                        matchingUsage.Length);
                contexts.AddRange(declarations.Select(declaration =>
                    DependencyContextClassifier.CreateUnavailable(
                        context,
                        declaration,
                        ignoredDeclarations,
                        reason)));
                continue;
            }

            if (!DependencyGraphIndex.TryCreate(
                    matchingGraphs[0],
                    out DependencyGraphIndex? graphIndex,
                    out string? graphError,
                    ct))
            {
                DependencyClassificationReason reason = Create(
                    DependencyClassificationReasonCode.MalformedDependencyGraph,
                    DependencyClassificationReasonKind.Blocking,
                    graphError!);
                contexts.AddRange(declarations.Select(declaration =>
                    DependencyContextClassifier.CreateUnavailable(
                        context,
                        declaration,
                        ignoredDeclarations,
                        reason)));
                continue;
            }

            if (project.OuterBuild is not null)
            {
                indexes.Add(graphIndex!);
                authoritative &= matchingUsage[0].Status == AnalysisStatus.Success;
            }

            contexts.AddRange(DependencyContextClassifier.Classify(
                project.Path,
                context,
                declarations,
                graphIndex!,
                matchingUsage[0],
                ignoredDeclarations,
                ct));
        }

        ContextDependencyClassification[] orderedContexts = [.. contexts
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
                StringComparer.Ordinal)
            .ThenBy(result => result.Type)
            .ThenBy(result => result.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(
                result => result.DeclarationIdentity?.CanonicalDefiningFilePath,
                StringComparer.Ordinal)
            .ThenBy(result => result.DeclarationIdentity?.SourceLine)
            .ThenBy(result => result.DeclarationIdentity?.Occurrence)];

        List<AnalysisDiagnostic> diagnostics = [];
        return new ProjectDependencyClassificationAnalysis(
            project.Path,
            orderedContexts,
            DependencyDeclarationAggregator.Aggregate(
                project,
                declarationsByContext,
                orderedContexts,
                indexes,
                authoritative && indexes.Count == project.TargetFrameworks.Count,
                diagnostics,
                ct))
        {
            Diagnostics = diagnostics
        };
    }

    internal static EvaluationContextIdentity CreateContext(
        EvaluatedTargetFramework evaluation)
    {
        return new EvaluationContextIdentity(
            evaluation.TargetFramework,
            evaluation.Configuration,
            evaluation.Platform,
            evaluation.RuntimeIdentifier);
    }

    private static DependencyClassificationReason CreateUnavailableContextReason(
        int graphCount,
        int usageCount)
    {
        if (graphCount == 0)
        {
            return Create(
                DependencyClassificationReasonCode.MissingDependencyGraph,
                DependencyClassificationReasonKind.Blocking,
                "No restored dependency graph matches the evaluation context.");
        }

        if (graphCount > 1)
        {
            return Create(
                DependencyClassificationReasonCode.AmbiguousDependencyGraph,
                DependencyClassificationReasonKind.Blocking,
                "Multiple restored dependency graphs match the evaluation context.");
        }

        return Create(
            DependencyClassificationReasonCode.MissingDependencyEvidence,
            DependencyClassificationReasonKind.Blocking,
            usageCount == 0
                ? "Dependency usage evidence is missing for the evaluation context."
                : "Dependency usage evidence is ambiguous for the evaluation context.");
    }

    private static bool MatchesGraphContext(
        EvaluatedTargetFramework evaluation,
        DependencyGraph graph)
    {
        return string.Equals(
                   evaluation.TargetFramework,
                   graph.TargetFramework,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.RuntimeIdentifier,
                   graph.RuntimeIdentifier,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesContext(
        EvaluatedTargetFramework evaluation,
        FrameworkDependencyUsageAnalysis usage)
    {
        return string.Equals(
                   evaluation.TargetFramework,
                   usage.TargetFramework,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.Configuration,
                   usage.Configuration,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.Platform,
                   usage.Platform,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.RuntimeIdentifier,
                   usage.RuntimeIdentifier,
                   StringComparison.OrdinalIgnoreCase);
    }
}

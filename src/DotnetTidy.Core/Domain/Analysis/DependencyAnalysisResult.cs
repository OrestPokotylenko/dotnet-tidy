using DotnetTidy.Core.Domain.Discovery;
using DotnetTidy.Core.Domain.Exclusions;

namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record DependencyAnalysisResult(
    ResolvedTarget Target,
    MSBuildInstanceInfo? MSBuildInstance,
    AnalysisCompletion Completion,
    IReadOnlyList<ProjectAnalysisResult> Projects,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics)
{
    public DependencyExclusionResult Exclusions { get; init; } = DependencyExclusionResult.Empty;

    public IReadOnlyList<BuildContext> Requests { get; init; } = [];

    // Phase C1: structural agreement alone cannot establish independent compiler authority.
    public RemovalCoverage Coverage => Requests.Count == 0 ? RemovalCoverage.Unknown : RemovalCoverage.Incomplete;

    public RemovalCoverage StructuralCoverage
    {
        get
        {
            if (Requests.Count == 0)
            {
                return RemovalCoverage.Unknown;
            }

            if (Projects.Select(project => project.ProjectPath).Distinct(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Count() != Projects.Count)
            {
                return RemovalCoverage.Incomplete;
            }
            var satisfied = new HashSet<BuildContext>();
            foreach (var project in Projects)
            {
                var remaining = Requests.ToHashSet();
                if (!project.IsSupported || project.Completion != AnalysisCompletion.Complete || remaining.Count != Requests.Count || project.Outcomes.Count != remaining.Count)
                {
                    return RemovalCoverage.Incomplete;
                }

                foreach (var outcome in project.Outcomes)
                {
                    var mapping = outcome.Mapping;
                    if (!remaining.Remove(mapping.Requested) || !mapping.AppliesTo(Target, project.ProjectPath))
                    {
                        return RemovalCoverage.Incomplete;
                    }

                    if (outcome.Status == ContextStatus.Satisfied && mapping.Build == true &&
                        outcome.Reason is null && outcome.Evidence is { } evidence &&
                        evidence.Matches(mapping) && outcome.Evaluations.SequenceEqual(evidence.Evaluations))
                    {
                        satisfied.Add(outcome.Mapping.Requested);
                    }
                    else if (outcome.Status != ContextStatus.Excluded || mapping.Build != false ||
                        outcome.Evaluations.Count != 0 || outcome.Evidence is not null)
                    {
                        return RemovalCoverage.Incomplete;
                    }
                }
            }

            return satisfied.SetEquals(Requests) ? RemovalCoverage.Complete : RemovalCoverage.Incomplete;
        }
    }

    public static AnalysisCompletion CalculateCompletion(
        IReadOnlyList<ProjectAnalysisResult> projects)
    {
        if (projects.Count == 0 || projects.All(project =>
                project.Completion == AnalysisCompletion.Failed))
        {
            return AnalysisCompletion.Failed;
        }

        return projects.All(project =>
            project.Completion == AnalysisCompletion.Complete)
            ? AnalysisCompletion.Complete
            : AnalysisCompletion.Incomplete;
    }
}

internal sealed record MSBuildInstanceInfo(
    string Name,
    string MSBuildPath,
    Version Version);

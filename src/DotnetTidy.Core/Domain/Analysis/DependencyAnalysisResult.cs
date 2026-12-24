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

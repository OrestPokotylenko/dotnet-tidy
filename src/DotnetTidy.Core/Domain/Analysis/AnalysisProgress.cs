namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record AnalysisProgress(
    AnalysisProgressStage Stage,
    string? ProjectPath,
    int CompletedProjects,
    int TotalProjects);

internal enum AnalysisProgressStage
{
    TargetResolved,
    SolutionRead,
    ProjectStarted,
    ProjectEvaluated,
    AssetsValidated,
    UsageAnalyzed,
    ProjectCompleted
}

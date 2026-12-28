using DotnetTidy.Cli.Reporting;
using DotnetTidy.Core.Domain.Analysis;

namespace DotnetTidy.Cli.Execution;

internal static class ExitCodeResolver
{
    public static int Resolve(
        ExecutionMode mode,
        DependencyAnalysisResult result)
    {
        // Incomplete analysis takes precedence over findings so CI never
        // reports a reliable check result from partial evidence.
        if (result.Completion != AnalysisCompletion.Complete)
        {
            return ExitCodes.IncompleteAnalysis;
        }

        if (!result.Exclusions.IsValid)
        {
            return ExitCodes.InvalidUsageOrTarget;
        }

        // Explicit analysis succeeds on structural coverage. Removal requires separate evidence.
        if (result.StructuralCoverage == RemovalCoverage.Incomplete)
        {
            return ExitCodes.IncompleteAnalysis;
        }

        AnalysisSummary summary = AnalysisSummary.Create(result);

        return mode == ExecutionMode.Check && summary.ActionableSafeToRemove > 0
            ? ExitCodes.CheckFailed
            : ExitCodes.Success;
    }
}

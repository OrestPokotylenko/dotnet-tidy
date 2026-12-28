using DotnetTidy.Core.Domain.Classification;

namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record ProjectAnalysisResult(
    string ProjectPath,
    bool IsSupported,
    AnalysisCompletion Completion,
    ProjectDependencyClassificationAnalysis? Classification,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics)
{
    public IReadOnlyList<ContextOutcome> Outcomes { get; init; } = [];
}

using DotnetTidy.Core.Domain.Analysis;

namespace DotnetTidy.Core.Domain.Classification;

internal sealed record ProjectDependencyClassificationAnalysis(
    string ProjectPath,
    IReadOnlyList<ContextDependencyClassification> Contexts,
    IReadOnlyList<DependencyDeclarationClassification> Declarations)
{
    public IReadOnlyList<AnalysisDiagnostic> Diagnostics { get; init; } = [];
}

using DotnetTidy.Core.Domain.Analysis;

namespace DotnetTidy.Core.Domain.Evaluation;

internal sealed record ReferenceResolutionAnalysis(
    string TargetFramework,
    string Configuration,
    string Platform,
    string? RuntimeIdentifier,
    AnalysisStatus Status,
    IReadOnlyList<ResolvedAssemblyReference> References,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics,
    IReadOnlyList<ReferenceConflict>? Conflicts = null,
    IReadOnlyList<string>? CompileInputs = null);

internal sealed record ReferenceConflict(
    string Path,
    string? PackageId,
    string? PackageVersion,
    string ItemType);

namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record AnalysisDiagnostic(
    string Source,
    string? Id,
    AnalysisDiagnosticSeverity Severity,
    string Message);

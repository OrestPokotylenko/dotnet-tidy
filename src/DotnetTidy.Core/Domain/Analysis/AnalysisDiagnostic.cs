namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record AnalysisDiagnostic(
    string Source,
    string? Id,
    AnalysisDiagnosticSeverity Severity,
    string Message,
    string? ProjectPath = null,
    string? TargetFramework = null,
    string? RuntimeIdentifier = null,
    string? Location = null);

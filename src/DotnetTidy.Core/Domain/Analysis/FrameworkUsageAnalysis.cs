namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record FrameworkUsageAnalysis(
    string TargetFramework,
    string Configuration,
    string Platform,
    string? RuntimeIdentifier,
    AnalysisStatus Status,
    IReadOnlyList<AssemblyUsage> Assemblies,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics,
    IReadOnlyList<string>? AnalyzerReferences = null,
    IReadOnlyList<RuntimeUsageEvidence>? RuntimeUsage = null,
    IReadOnlySet<string>? SourceGeneratorPaths = null);

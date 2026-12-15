namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record FrameworkDependencyUsageAnalysis(
    string TargetFramework,
    string Configuration,
    string Platform,
    string? RuntimeIdentifier,
    AnalysisStatus Status,
    IReadOnlyList<DependencyUsage> Dependencies,
    IReadOnlyList<AssemblyDependencyMapping> AssemblyMappings,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics);

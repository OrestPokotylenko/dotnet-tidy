namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record FrameworkAssemblyMappingAnalysis(
    string TargetFramework,
    string Configuration,
    string Platform,
    string? RuntimeIdentifier,
    AnalysisStatus Status,
    IReadOnlyList<AssemblyDependencyMapping> Assemblies,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics);

namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record FrameworkAssemblyMappingAnalysis(
    string TargetFramework,
    string Configuration,
    string Platform,
    string? RuntimeIdentifier,
    AnalysisStatus Status,
    IReadOnlyList<AssemblyDependencyMapping> Assemblies,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics,
    IReadOnlyDictionary<string, RejectedCompileAsset>? Rejections = null);

internal sealed record RejectedCompileAsset(
    string PackageId,
    FrameworkSubstitution? Substitution);

internal sealed record FrameworkSubstitution(
    string FrameworkName,
    string? FrameworkVersion,
    string ReferencePath,
    string PackageAssemblyVersion,
    string FrameworkAssemblyVersion);

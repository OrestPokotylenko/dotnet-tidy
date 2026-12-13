namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record AssemblyDependencyMapping(
    AssemblyUsage Assembly,
    AssemblyMappingStatus Status,
    IReadOnlyList<AssemblyOriginCandidate> Candidates,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics);

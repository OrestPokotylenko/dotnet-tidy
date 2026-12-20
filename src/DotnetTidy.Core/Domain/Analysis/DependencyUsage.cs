using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;

namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record DependencyUsage(
    string Id,
    string? Version,
    DependencyType Type,
    bool IsDirectDependency,
    bool IsDeclarationOnly,
    DependencyUsageStatus Status,
    DependencyAssets? Assets,
    ProjectReference? ProjectReference,
    IReadOnlyList<AssemblyDependencyMapping> Assemblies,
    IReadOnlyList<AnalysisDiagnostic> Diagnostics,
    IReadOnlyList<DependencyParticipationEvidence>? ParticipationEvidence = null,
    IReadOnlyList<RuntimeUsageEvidence>? RuntimeUsage = null)
{
    public bool HasReliableParticipation =>
        Status != DependencyUsageStatus.Unknown &&
        ParticipationEvidence?.Any(item => item.IsPositive) == true;
}

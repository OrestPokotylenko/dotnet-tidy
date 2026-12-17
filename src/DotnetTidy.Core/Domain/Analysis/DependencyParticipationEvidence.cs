namespace DotnetTidy.Core.Domain.Analysis;

internal enum DependencyParticipationKind
{
    MsBuildImport,
    AnalyzerReference
}

internal sealed record DependencyParticipationEvidence(
    DependencyParticipationKind Kind,
    string AssetPath,
    string Detail);

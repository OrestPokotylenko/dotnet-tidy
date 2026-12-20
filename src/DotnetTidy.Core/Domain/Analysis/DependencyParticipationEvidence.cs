namespace DotnetTidy.Core.Domain.Analysis;

internal enum DependencyParticipationKind
{
    MsBuildImport,
    AnalyzerReference,
    SourceGenerator
}

internal sealed record DependencyParticipationEvidence(
    DependencyParticipationKind Kind,
    string AssetPath,
    string Detail)
{
    public bool IsPositive => Kind is
        DependencyParticipationKind.MsBuildImport or DependencyParticipationKind.SourceGenerator;
}

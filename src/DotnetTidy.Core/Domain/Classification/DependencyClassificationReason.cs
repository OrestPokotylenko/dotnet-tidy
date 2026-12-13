namespace DotnetTidy.Core.Domain.Classification;

internal sealed record DependencyClassificationReason(
    DependencyClassificationReasonCode Code,
    DependencyClassificationReasonKind Kind,
    string Message,
    IReadOnlyList<DependencyClassificationEvidence> Evidence);

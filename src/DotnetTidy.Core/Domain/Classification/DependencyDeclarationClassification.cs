namespace DotnetTidy.Core.Domain.Classification;

internal sealed record DependencyDeclarationClassification(
    DependencyDeclarationIdentity Identity,
    string Id,
    DependencyClassification Classification,
    bool IsModificationAllowed,
    IReadOnlyList<ContextDependencyClassification> Contexts,
    IReadOnlyList<DependencyClassificationReason> Reasons,
    string? SourceFilePath = null);

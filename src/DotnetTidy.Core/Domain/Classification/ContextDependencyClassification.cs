using DotnetTidy.Core.Domain.Dependencies;

namespace DotnetTidy.Core.Domain.Classification;

internal sealed record ContextDependencyClassification(
    EvaluationContextIdentity Context,
    string Id,
    string? Version,
    DependencyType Type,
    bool IsDirectDependency,
    DependencyDeclarationIdentity? DeclarationIdentity,
    DependencyPresence Presence,
    DependencyClassification? Classification,
    bool IsModificationAllowed,
    IReadOnlyList<DependencyClassificationReason> Reasons);

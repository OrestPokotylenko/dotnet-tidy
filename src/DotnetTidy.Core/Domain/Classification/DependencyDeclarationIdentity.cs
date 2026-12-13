using DotnetTidy.Core.Domain.Dependencies;

namespace DotnetTidy.Core.Domain.Classification;

internal sealed record DependencyDeclarationIdentity(
    DependencyType Type,
    string CanonicalDependencyId,
    string CanonicalDefiningFilePath,
    string CanonicalSourceFilePath,
    int SourceLine,
    int SourceColumn,
    string UnevaluatedInclude,
    int Occurrence,
    bool IsReliable);

using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;

namespace DotnetTidy.Core.Classification;

internal sealed record DependencyDeclaration(
    string Id,
    DependencyType Type,
    string DefiningProjectPath,
    DependencyDeclarationLocation? Location,
    bool IsImplicit,
    ProjectReference? ProjectReference,
    DependencyDeclarationIdentity Identity);

internal sealed record ContextDependencyDeclarations(
    EvaluationContextIdentity Context,
    IReadOnlyList<DependencyDeclaration> Declarations);

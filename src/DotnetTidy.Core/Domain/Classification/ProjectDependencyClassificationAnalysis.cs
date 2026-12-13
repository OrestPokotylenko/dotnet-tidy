namespace DotnetTidy.Core.Domain.Classification;

internal sealed record ProjectDependencyClassificationAnalysis(
    string ProjectPath,
    IReadOnlyList<ContextDependencyClassification> Contexts,
    IReadOnlyList<DependencyDeclarationClassification> Declarations);

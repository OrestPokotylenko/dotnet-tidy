namespace DotnetTidy.Core.Domain.Evaluation;

internal sealed record DependencyDeclarationLocation(
    string FilePath,
    int Line,
    int Column,
    string UnevaluatedInclude,
    bool IsImported);

namespace DotnetTidy.Core.Domain.Evaluation;

internal record EvaluatedProject(
    string Path,
    IReadOnlyList<EvaluatedTargetFramework> TargetFrameworks);

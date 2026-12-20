namespace DotnetTidy.Core.Domain.Evaluation;

internal record EvaluatedProject(
    string Path,
    IReadOnlyList<EvaluatedTargetFramework> TargetFrameworks,
    EvaluatedOuterBuild? OuterBuild = null);

internal sealed record EvaluatedOuterBuild(
    IReadOnlyList<PackageReference> PackageReferences,
    IReadOnlyList<string> ImportedFiles);

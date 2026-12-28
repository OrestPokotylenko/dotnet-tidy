namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record DependencyAnalysisRequest(
    string WorkingDirectory,
    string? ProjectPath = null,
    string? SolutionPath = null,
    IReadOnlyList<BuildContext>? Contexts = null);

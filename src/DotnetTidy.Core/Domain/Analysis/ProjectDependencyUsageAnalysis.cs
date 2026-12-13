namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record ProjectDependencyUsageAnalysis(
    string ProjectPath,
    IReadOnlyList<FrameworkDependencyUsageAnalysis> Frameworks);

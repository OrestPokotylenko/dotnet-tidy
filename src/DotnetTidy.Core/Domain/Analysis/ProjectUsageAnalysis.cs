namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record ProjectUsageAnalysis(
    string ProjectPath,
    IReadOnlyList<FrameworkUsageAnalysis> Frameworks);

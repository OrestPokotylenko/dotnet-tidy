namespace DotnetTidy.Core.Domain.Discovery;

internal sealed record SolutionProjectEntry(
    string Path,
    bool IsSupported);

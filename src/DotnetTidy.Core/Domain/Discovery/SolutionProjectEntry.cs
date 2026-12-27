using DotnetTidy.Core.Domain.Analysis;

namespace DotnetTidy.Core.Domain.Discovery;

internal sealed record SolutionProjectEntry(
    string Path,
    bool IsSupported)
{
    public IReadOnlyList<ProjectMapping> Mappings { get; init; } = [];
}

namespace DotnetTidy.Core.Domain.Dependencies;

internal sealed record DependencyEdge(
    string SourceId,
    string TargetId,
    string RequestedVersionRange);

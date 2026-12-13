namespace DotnetTidy.Core.Domain.Dependencies;

internal sealed record DependencyGraph(
    string TargetFramework,
    string? RuntimeIdentifier,
    IReadOnlyList<string> PackageFolders,
    IReadOnlyDictionary<string, DependencyNode> Nodes,
    IReadOnlyList<DependencyEdge> Edges);

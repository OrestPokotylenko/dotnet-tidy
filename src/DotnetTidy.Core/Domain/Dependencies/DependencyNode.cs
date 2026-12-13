namespace DotnetTidy.Core.Domain.Dependencies;

internal sealed record DependencyNode(
    string Id,
    string Version,
    DependencyType Type,
    bool IsDirectDependency,
    string? PackagePath,
    string? ProjectPath,
    DependencyAssets Assets);

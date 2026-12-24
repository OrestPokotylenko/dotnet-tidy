namespace DotnetTidy.Core.Domain.Dependencies;

internal sealed record DependencyNode(
    string Id,
    string Version,
    DependencyType Type,
    bool IsDirectDependency,
    string? PackagePath,
    string? ProjectPath,
    DependencyAssets Assets,
    // Only dependencies recorded on this restore target. Null means unexamined.
    IReadOnlyList<string>? OmittedDependencyIds = null);

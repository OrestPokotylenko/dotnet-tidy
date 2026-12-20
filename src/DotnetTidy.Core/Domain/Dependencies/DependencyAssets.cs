namespace DotnetTidy.Core.Domain.Dependencies;

internal sealed record DependencyAssets(
    IReadOnlyList<string> Compile,
    IReadOnlyList<string> Runtime,
    IReadOnlyList<string> Native,
    IReadOnlyList<string> Build,
    IReadOnlyList<string> BuildTransitive,
    IReadOnlyList<string> BuildMultiTargeting,
    IReadOnlyList<string> Analyzers,
    IReadOnlyList<string> ContentFiles,
    IReadOnlyList<RuntimeTargetAsset> RuntimeTargets,
    IReadOnlyList<string> Resources,
    IReadOnlyList<string> Tools,
    bool HasLibraryInventory,
    IReadOnlyList<string>? SyntheticRuntimeAssets = null);

internal sealed record RuntimeTargetAsset(string Path, string Rid, string AssetType);

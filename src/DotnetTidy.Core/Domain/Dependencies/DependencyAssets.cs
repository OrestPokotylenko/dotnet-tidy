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
    IReadOnlyList<string>? SyntheticRuntimeAssets = null,
    // The restore snapshot can list files outside the target asset groups.
    // Null means no usable file list, even if a library entry exists.
    IReadOnlyList<string>? RestoredPackageFiles = null);

internal sealed record RuntimeTargetAsset(string Path, string Rid, string AssetType);

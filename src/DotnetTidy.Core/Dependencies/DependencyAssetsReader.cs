using DotnetTidy.Core.Domain.Dependencies;
using NuGet.ProjectModel;

namespace DotnetTidy.Core.Dependencies;

internal static class DependencyAssetsReader
{
    public static DependencyAssets Read(
        LockFileTargetLibrary targetLibrary,
        LockFileLibrary? library)
    {
        string[] buildAssets = GetPaths(targetLibrary.Build);
        string[] runtimeAssets = GetPaths(targetLibrary.RuntimeAssemblies);
        string[] syntheticRuntimeAssets = string.Equals(
                targetLibrary.Type,
                "project",
                StringComparison.OrdinalIgnoreCase)
            ? [.. runtimeAssets.Where(IsProjectReferencePlaceholder)]
            : [];

        return new DependencyAssets(
            Compile: GetPaths(targetLibrary.CompileTimeAssemblies),
            Runtime: runtimeAssets,
            Native: GetPaths(targetLibrary.NativeLibraries),

            Build: [.. buildAssets.Where(path =>
            path.StartsWith(
                "build/",
                StringComparison.OrdinalIgnoreCase))],

            BuildTransitive: [.. buildAssets.Where(path =>
            path.StartsWith(
                "buildTransitive/",
                StringComparison.OrdinalIgnoreCase))],

            BuildMultiTargeting: GetPaths(
                targetLibrary.BuildMultiTargeting),

            Analyzers: GetAnalyzers(library),
            ContentFiles: GetPaths(targetLibrary.ContentFiles),
            RuntimeTargets: [.. targetLibrary.RuntimeTargets
                .Where(item => IsActualAsset(item.Path))
                .Select(item => new RuntimeTargetAsset(item.Path, item.Runtime, item.AssetType))],
            Resources: GetPaths(targetLibrary.ResourceAssemblies),
            Tools: GetPaths(targetLibrary.ToolsAssemblies),

            HasLibraryInventory: library is not null,
            SyntheticRuntimeAssets: syntheticRuntimeAssets,
            RestoredPackageFiles: library?.Files is { Count: > 0 } files &&
                string.Equals(targetLibrary.Type, "package", StringComparison.OrdinalIgnoreCase)
                ? [.. files]
                : null);
    }

    private static string[] GetPaths(
        IEnumerable<LockFileItem> items)
    {
        return [.. items
            .Select(item => item.Path)
            .Where(IsActualAsset)];
    }

    private static string[] GetAnalyzers(LockFileLibrary? library)
    {
        if (library is null)
        {
            return [];
        }

        return [.. library.Files.Where(path =>
            path.StartsWith(
                "analyzers/",
                StringComparison.OrdinalIgnoreCase) &&
            path.EndsWith(
                ".dll",
                StringComparison.OrdinalIgnoreCase))];
    }

    private static bool IsActualAsset(string path)
    {
        return !string.Equals(
            Path.GetFileName(path),
            "_._",
            StringComparison.Ordinal);
    }

    private static bool IsProjectReferencePlaceholder(string path)
    {
        string normalizedPath = path.Replace('\\', '/');
        return normalizedPath.StartsWith(
            "bin/placeholder/",
            StringComparison.OrdinalIgnoreCase);
    }
}

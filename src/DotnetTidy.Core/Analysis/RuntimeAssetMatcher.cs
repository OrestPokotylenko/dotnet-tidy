using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;

namespace DotnetTidy.Core.Analysis;

internal sealed class RuntimeAssetMatcher
{
    private readonly Dictionary<string, List<Owner>> _managed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Platform, Dictionary<string, List<Owner>>> _native = [];

    private enum Platform
    {
        Unknown, Windows, Linux, MacOS
    }

    public static ILookup<string, RuntimeUsageEvidence> Find(
        DependencyGraph graph,
        IReadOnlyList<RuntimeUsageEvidence> requests,
        List<AnalysisDiagnostic> diagnostics,
        CancellationToken ct)
    {
        if (!requests.Any(request => !string.IsNullOrWhiteSpace(request.Name)))
        {
            return Enumerable.Empty<RuntimeUsageEvidence>().ToLookup(_ => string.Empty);
        }

        var index = new RuntimeAssetMatcher(graph, ct);
        List<(string Id, RuntimeUsageEvidence Evidence)> matches = [];
        foreach (var request in requests)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                continue;
            }

            string name = request.Name;
            IEnumerable<Owner> owners;
            if (request.Kind == RuntimeUsageKind.AssemblyLoad)
            {
                // A filename cannot verify a display name's version, culture or public key.
                if (name.Contains(',', StringComparison.Ordinal))
                {
                    Warn("DTU2016", $"Cannot verify assembly identity constraints for '{name}' from restored filenames.");
                    continue;
                }
                owners = index._managed.GetValueOrDefault(name) ?? [];
            }
            else if (request.Kind == RuntimeUsageKind.AssemblyPath)
            {
                string file = FileName(name);
                if (!file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                owners = (index._managed.GetValueOrDefault(file[..^4]) ?? [])
                    .Where(owner => string.Equals(FileName(owner.Asset.Path), file,
                        GetPlatform(owner.Asset.RuntimeIdentifier) == Platform.Windows
                            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            }
            else
            {
                owners = index.FindNative(name, request.Kind);
            }

            var candidates = owners.Distinct().OrderBy(owner => owner.Id, StringComparer.OrdinalIgnoreCase)
                .ThenBy(owner => owner.Asset.Path, StringComparer.Ordinal).ToArray();
            if (candidates.Length == 0)
            {
                continue;
            }
            string[] ids = [.. candidates.Select(owner => owner.Id).Distinct(StringComparer.OrdinalIgnoreCase)];
            if (ids.Length > 1)
            {
                Warn("DTU2017", $"Ambiguous runtime asset ownership for '{name}': {string.Join(", ", ids)}.");
                continue;
            }
            foreach (var owner in candidates)
            {
                matches.Add((owner.Id, request with { Match = owner.Asset }));
            }
        }

        return matches.Distinct().ToLookup(match => match.Id, match => match.Evidence, StringComparer.OrdinalIgnoreCase);

        void Warn(string id, string message) => diagnostics.Add(new("RuntimeUsage", id,
            AnalysisDiagnosticSeverity.Warning, message, TargetFramework: graph.TargetFramework, RuntimeIdentifier: graph.RuntimeIdentifier));
    }

    private RuntimeAssetMatcher(DependencyGraph graph, CancellationToken ct)
    {
        foreach (var node in graph.Nodes.Values.Where(node => node.Type == DependencyType.Package))
        {
            ct.ThrowIfCancellationRequested();
            foreach (string path in node.Assets.Runtime)
            {
                Index(node.Id, new(path, "runtime", graph.RuntimeIdentifier, false));
            }
            foreach (string path in node.Assets.Native)
            {
                Index(node.Id, new(path, "native", graph.RuntimeIdentifier, false));
            }

            // NuGet already selected the compatible group (including fallback) for a concrete RID.
            if (string.IsNullOrEmpty(graph.RuntimeIdentifier))
            {
                foreach (var target in node.Assets.RuntimeTargets)
                {
                    Index(node.Id, new(target.Path, target.AssetType, target.Rid, true));
                }
            }
        }
    }

    private void Index(string id, RuntimeAssetMatch asset)
    {
        string file = FileName(asset.Path);
        var owner = new Owner(id, asset);
        if (string.Equals(asset.AssetType, "runtime", StringComparison.OrdinalIgnoreCase) &&
            file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
            !file.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
        {
            Add(_managed, file[..^4], owner);
        }
        else if (string.Equals(asset.AssetType, "native", StringComparison.OrdinalIgnoreCase))
        {
            var platform = GetPlatform(asset.RuntimeIdentifier);
            if (!_native.TryGetValue(platform, out var files))
            {
                files = new(platform == Platform.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                _native.Add(platform, files);
            }

            Add(files, file, owner);
        }
    }

    private IEnumerable<Owner> FindNative(string name, RuntimeUsageKind kind)
    {
        foreach (var (platform, files) in _native)
        {
            foreach (string file in NativeFileNames(name, kind, platform))
            {
                if (files.TryGetValue(file, out var owners))
                {
                    foreach (var owner in owners)
                    {
                        yield return owner;
                    }
                }
            }
        }
    }

    // Only the naming convention comes from the RID. NuGet selects the actual assets.
    private static Platform GetPlatform(string? rid) => rid?.Split('-', 2)[0] switch
    {
        "win" => Platform.Windows,
        "linux" => Platform.Linux,
        "osx" => Platform.MacOS,
        _ => Platform.Unknown
    };

    private static IEnumerable<string> NativeFileNames(string name, RuntimeUsageKind kind, Platform platform)
    {
        // Interpret separators for the target even when analysis runs on a different OS.
        string path = platform == Platform.Windows ? name.Replace('\\', '/') : name;
        string file = path[(path.LastIndexOf('/') + 1)..];
        if (file.Length == 0 || file is "." or "..")
        {
            yield break;
        }

        yield return file;

        // The simple NativeLibrary overloads pass the path directly to the OS.
        if (kind == RuntimeUsageKind.NativeLibraryLoad || platform == Platform.Unknown ||
            path.StartsWith('/') || (platform == Platform.Windows && path.Length > 1 && path[1] == ':'))
        {
            yield break;
        }

        if (platform == Platform.Windows)
        {
            if (!file.EndsWith('.') && !file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                yield return file + ".dll";
            }
            yield break;
        }

        // Relative Unix paths allow the suffix but only bare names permit a lib prefix.
        string suffix = platform == Platform.Linux ? ".so" : ".dylib";
        yield return file + suffix;
        if (file == path)
        {
            yield return "lib" + file;
            yield return "lib" + file + suffix;
        }
    }

    private static string FileName(string path) => Path.GetFileName(path.Replace('\\', '/'));

    private static void Add(Dictionary<string, List<Owner>> index, string key, Owner owner)
    {
        if (!index.TryGetValue(key, out var owners))
        {
            owners = [];
            index.Add(key, owners);
        }
        owners.Add(owner);
    }

    private sealed record Owner(string Id, RuntimeAssetMatch Asset);
}

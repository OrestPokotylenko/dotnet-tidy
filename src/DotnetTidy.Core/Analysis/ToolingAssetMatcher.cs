using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.IO;

namespace DotnetTidy.Core.Analysis;

internal static class ToolingAssetMatcher
{
    internal sealed record Match(
        string Id, string Version, string Asset, string Path, bool IsAnalyzer, bool HasLocation = true)
    {
        public bool Equals(Match? other) =>
            other is not null &&
            StringComparer.OrdinalIgnoreCase.Equals(Id, other.Id) &&
            Version == other.Version &&
            PathUtilities.Comparer.Equals(Path, other.Path) &&
            IsAnalyzer == other.IsAnalyzer && HasLocation == other.HasLocation;

        public override int GetHashCode() => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(Id), Version,
            PathUtilities.Comparer.GetHashCode(Path), IsAnalyzer, HasLocation);
    }

    public static IEnumerable<IGrouping<string, Match>> Find(
        IEnumerable<DependencyGraph> graphs,
        IEnumerable<string> imports,
        IEnumerable<string> references,
        CancellationToken ct)
    {
        HashSet<string> imported = new(imports.Select(path => PathUtilities.Normalize(path)), PathUtilities.Comparer);
        HashSet<string> registered = new(references.Select(path => PathUtilities.Normalize(path)), PathUtilities.Comparer);
        List<Match> matches = [];

        foreach (DependencyGraph graph in graphs)
        {
            foreach (DependencyNode node in graph.Nodes.Values)
            {
                ct.ThrowIfCancellationRequested();
                if (node.Type != DependencyType.Package)
                {
                    continue;
                }

                if (imported.Count > 0)
                {
                    Collect(node.Assets.Build.Concat(node.Assets.BuildTransitive)
                        .Concat(node.Assets.BuildMultiTargeting), imported, false);
                }

                if (registered.Count > 0)
                {
                    Collect(node.Assets.Analyzers, registered, true);
                }

                void Collect(IEnumerable<string> assets, HashSet<string> observed, bool analyzer)
                {
                    if (node.PackagePath is null || graph.PackageFolders.Count == 0)
                    {
                        // A suffix can flag missing metadata, never establish ownership.
                        foreach (string asset in assets)
                        {
                            string suffix = Path.DirectorySeparatorChar + asset.Replace('/', Path.DirectorySeparatorChar);
                            foreach (string path in observed)
                            {
                                if (path.Length >= suffix.Length &&
                                    PathUtilities.Comparer.Equals(path[^suffix.Length..], suffix))
                                {
                                    matches.Add(new Match(node.Id, node.Version, asset, path, analyzer, HasLocation: false));
                                }
                            }
                        }

                        return;
                    }

                    foreach (string folder in graph.PackageFolders)
                    {
                        foreach (string asset in assets)
                        {
                            string path = PathUtilities.Normalize(Path.Combine(node.PackagePath, asset), folder);
                            if (observed.Contains(path))
                            {
                                matches.Add(new Match(node.Id, node.Version, asset, path, analyzer));
                            }
                        }
                    }
                }
            }
        }

        // Repeated TFM/RID observations of the same installed asset have one owner.
        return matches.OrderBy(match => match.Asset, StringComparer.Ordinal)
            .ThenBy(match => match.Id, StringComparer.Ordinal)
            .ThenBy(match => match.Path, StringComparer.Ordinal)
            .Distinct()
            .GroupBy(match => match.Path, PathUtilities.Comparer);
    }
}

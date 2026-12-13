using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.IO;

namespace DotnetTidy.Core.Classification;

internal static class DependencyClassificationMatcher
{
    public static Dictionary<string, List<DependencyDeclaration>>
        MatchDeclarationsToNodes(
            IReadOnlyList<DependencyDeclaration> declarations,
            DependencyGraph graph)
    {
        var result = new Dictionary<string, List<DependencyDeclaration>>(
            StringComparer.OrdinalIgnoreCase);

        foreach (DependencyDeclaration declaration in declarations)
        {
            DependencyNode? node = graph.Nodes.Values.SingleOrDefault(node =>
                MatchesDeclaration(declaration, node));

            if (node is null)
            {
                continue;
            }

            if (!result.TryGetValue(
                    node.Id,
                    out List<DependencyDeclaration>? matches))
            {
                matches = [];
                result.Add(node.Id, matches);
            }

            matches.Add(declaration);
        }

        return result;
    }

    public static bool MatchesDeclarationOnlyUsage(
        DependencyDeclaration declaration,
        DependencyUsage dependency)
    {
        return declaration.Type == dependency.Type &&
               declaration.Type == DependencyType.Project &&
               PathUtilities.Comparer.Equals(
                   PathUtilities.Normalize(declaration.Id),
                   PathUtilities.Normalize(dependency.Id));
    }

    public static bool HasReliableOwnUsage(
        DependencyNode node,
        IReadOnlyDictionary<string, DependencyUsage[]> usageByNode)
    {
        DependencyUsage? usage = GetUsage(node, usageByNode);

        return usage?.Assemblies.Any(mapping =>
            mapping.Status == AssemblyMappingStatus.Mapped &&
            mapping.Assembly.IsUsed == true &&
            mapping.Candidates.Count == 1 &&
            string.Equals(
                mapping.Candidates[0].DependencyId,
                node.Id,
                StringComparison.OrdinalIgnoreCase)) == true;
    }

    public static DependencyUsage? GetUsage(
        DependencyNode node,
        IReadOnlyDictionary<string, DependencyUsage[]> usageByNode)
    {
        return usageByNode.TryGetValue(
                   CreateUsageKey(node.Type, node.Id),
                   out DependencyUsage[]? matches) &&
               matches.Length == 1
            ? matches[0]
            : null;
    }

    public static string CreateUsageKey(DependencyType type, string id)
    {
        return $"{type}:{id.ToUpperInvariant()}";
    }

    private static bool MatchesDeclaration(
        DependencyDeclaration declaration,
        DependencyNode node)
    {
        if (declaration.Type != node.Type)
        {
            return false;
        }

        return declaration.Type switch
        {
            DependencyType.Package => string.Equals(
                declaration.Id,
                node.Id,
                StringComparison.OrdinalIgnoreCase),
            DependencyType.Project => node.ProjectPath is not null &&
                PathUtilities.Comparer.Equals(
                    PathUtilities.Normalize(declaration.Id),
                    PathUtilities.Normalize(node.ProjectPath)),
            _ => false
        };
    }
}

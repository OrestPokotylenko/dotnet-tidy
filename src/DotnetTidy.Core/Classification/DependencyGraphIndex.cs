using DotnetTidy.Core.Domain.Dependencies;

namespace DotnetTidy.Core.Classification;

internal sealed class DependencyGraphIndex
{
    private readonly Dictionary<string, List<string>> _incoming;
    private readonly Dictionary<string, RootReachability> _rootReachability;

    private DependencyGraphIndex(
        DependencyGraph graph,
        Dictionary<string, List<string>> incoming,
        Dictionary<string, RootReachability> rootReachability)
    {
        Graph = graph;
        _incoming = incoming;
        _rootReachability = rootReachability;
    }

    public DependencyGraph Graph
    {
        get;
    }

    public static bool TryCreate(
        DependencyGraph graph,
        out DependencyGraphIndex? index,
        out string? error,
        CancellationToken ct = default)
    {
        var incoming = graph.Nodes.Keys.ToDictionary(
            id => id,
            _ => new List<string>(),
            StringComparer.OrdinalIgnoreCase);
        var outgoing = graph.Nodes.Keys.ToDictionary(
            id => id,
            _ => new List<string>(),
            StringComparer.OrdinalIgnoreCase);

        foreach (DependencyEdge edge in graph.Edges)
        {
            ct.ThrowIfCancellationRequested();

            if (!outgoing.TryGetValue(edge.SourceId, out List<string>? targets) ||
                !incoming.TryGetValue(edge.TargetId, out List<string>? sources))
            {
                index = null;
                error = $"Dependency edge '{edge.SourceId}' -> '{edge.TargetId}' references a missing node.";
                return false;
            }

            targets.Add(edge.TargetId);
            sources.Add(edge.SourceId);
        }

        foreach (List<string> values in incoming.Values)
        {
            values.Sort(StringComparer.OrdinalIgnoreCase);
        }

        foreach (List<string> values in outgoing.Values)
        {
            values.Sort(StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, RootReachability> rootReachability =
            CalculateRootReachability(graph, outgoing, ct);

        index = new DependencyGraphIndex(
            graph,
            incoming,
            rootReachability);
        error = null;
        return true;
    }

    public string? GetExclusiveDirectRoot(string nodeId)
    {
        return _rootReachability.TryGetValue(nodeId, out RootReachability state) &&
               !state.HasMultipleRoots
            ? state.SingleRoot
            : null;
    }

    public IReadOnlyDictionary<string, string> FindAncestorsOfAny(
        IReadOnlyCollection<string> nodeIds,
        CancellationToken ct = default)
    {
        var witnesses = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        foreach (string nodeId in nodeIds.OrderBy(
                     id => id,
                     StringComparer.OrdinalIgnoreCase))
        {
            if (witnesses.TryAdd(nodeId, nodeId))
            {
                queue.Enqueue(nodeId);
            }
        }

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string nodeId = queue.Dequeue();
            string witness = witnesses[nodeId];

            foreach (string source in _incoming[nodeId])
            {
                if (witnesses.TryAdd(source, witness))
                {
                    queue.Enqueue(source);
                }
            }
        }

        return witnesses;
    }

    private static Dictionary<string, RootReachability>
        CalculateRootReachability(
            DependencyGraph graph,
            Dictionary<string, List<string>> outgoing,
            CancellationToken ct)
    {
        var states = graph.Nodes.Keys.ToDictionary(
            id => id,
            _ => default(RootReachability),
            StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        foreach (DependencyNode root in graph.Nodes.Values
                     .Where(node => node.IsDirectDependency)
                     .OrderBy(node => node.Id, StringComparer.OrdinalIgnoreCase))
        {
            RootReachability merged = states[root.Id].Merge(root.Id);

            if (merged != states[root.Id])
            {
                states[root.Id] = merged;
                queue.Enqueue(root.Id);
            }
        }

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string source = queue.Dequeue();
            RootReachability sourceState = states[source];

            foreach (string target in outgoing[source])
            {
                RootReachability merged = states[target].Merge(sourceState);

                if (merged != states[target])
                {
                    states[target] = merged;
                    queue.Enqueue(target);
                }
            }
        }

        return states;
    }

    private readonly record struct RootReachability(
        string? SingleRoot,
        bool HasMultipleRoots)
    {
        public RootReachability Merge(string root)
        {
            return Merge(new RootReachability(root, HasMultipleRoots: false));
        }

        public RootReachability Merge(RootReachability other)
        {
            if (HasMultipleRoots || other.HasMultipleRoots)
            {
                return new RootReachability(null, HasMultipleRoots: true);
            }

            if (SingleRoot is null)
            {
                return other;
            }

            if (other.SingleRoot is null || string.Equals(
                    SingleRoot,
                    other.SingleRoot,
                    StringComparison.OrdinalIgnoreCase))
            {
                return this;
            }

            return new RootReachability(null, HasMultipleRoots: true);
        }
    }
}

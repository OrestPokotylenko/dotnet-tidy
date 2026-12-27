using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.IO;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Graph;

namespace DotnetTidy.Core.Evaluation;

internal sealed class SolutionProperties
{
    private SolutionProperties(string project, BuildContext selection, BuildContext effective,
        IReadOnlyDictionary<string, string> properties)
    {
        Project = project;
        Selection = selection;
        Effective = effective;
        Properties = properties;
    }

    public string Project
    {
        get;
    }
    public BuildContext Selection
    {
        get;
    }
    public BuildContext Effective
    {
        get;
    }
    public IReadOnlyDictionary<string, string> Properties
    {
        get;
    }

    // ProjectGraph supplies the SDK's configuration XML. Its graph-only switches must
    // never become global properties for ordinary project or workspace evaluation.
    private static readonly string[] _keys = ["BuildingSolutionFile", "SolutionDir", "SolutionPath",
        "SolutionName", "SolutionFileName", "SolutionExt", "CurrentSolutionConfigurationContents"];

    public static void Resolve(string path,
        Dictionary<BuildContext, IReadOnlyDictionary<string, ProjectMapping>> mappings, CancellationToken ct)
    {
        foreach (var group in mappings.GroupBy(pair => pair.Value.Values.FirstOrDefault(m => m.Selection != null)?.Selection).ToArray())
        {
            if (group.Key is not { } selection || !group.First().Value.Values.Any(m => m.Build == true))
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            using ProjectCollection collection = new();
            Dictionary<string, SolutionProperties> properties = new(PathUtilities.Comparer);
            string? problem = null;
            try
            {
                ProjectGraphEntryPoint entry = new(path, new Dictionary<string, string>
                {
                    ["Configuration"] = selection.Configuration,
                    ["Platform"] = selection.Platform
                });
                ProjectGraph graph = new([entry], collection, null, 1, ct);
                foreach (var node in graph.EntryPointNodes)
                {
                    var globals = node.ProjectInstance.GlobalProperties;
                    string file = node.ProjectInstance.FullPath;
                    if (group.First().Value.TryGetValue(file, out var mapping) && mapping.Effective is { } effective &&
                        globals["Configuration"] == effective.Configuration && ProjectMapping.SamePlatform(globals["Platform"], effective.Platform) &&
                        globals["BuildingSolutionFile"] == "true" && PathUtilities.Comparer.Equals(globals["SolutionPath"], path))
                    {
                        properties.Add(file, new(file, selection, new(globals["Configuration"], globals["Platform"]),
                            _keys.ToDictionary(key => key, key => globals[key])));
                    }
                }
            }
            catch (Exception ex) when (ex is AggregateException or InvalidOperationException or ArgumentException or
                KeyNotFoundException or IOException or Microsoft.Build.Exceptions.InvalidProjectFileException or
                Microsoft.Build.Exceptions.CircularDependencyException)
            {
                ct.ThrowIfCancellationRequested();
                problem = ex.GetBaseException().Message;
                properties.Clear();
            }

            foreach (var pair in group)
            {
                mappings[pair.Key] = pair.Value.ToDictionary(item => item.Key, item =>
                    item.Value.Build != true ? item.Value :
                    properties.TryGetValue(item.Key, out var globals)
                        ? item.Value.Reconcile(globals)
                        : ProjectMapping.Missing(item.Key, item.Value.Requested, problem ?? "No matching SDK solution entry point."),
                    PathUtilities.Comparer);
            }
        }
    }
}

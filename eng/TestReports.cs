using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

internal sealed record Case(string Class, string Method, string DisplayName);

internal static class TestReports
{
    internal static XElement Validate(XElement root, string binary, IEnumerable<Case> expected)
    {
        var assembly = root.Elements("assembly").Single();
        if (root.Name != "assemblies" || (string?)assembly.Attribute("name") != binary ||
            (int?)assembly.Attribute("errors") != 0 || root.Descendants("error").Any())
        {
            throw new InvalidDataException($"Invalid assembly or errors in report for {binary}.");
        }

        var missing = expected.ToHashSet();
        int passed = 0, skipped = 0;
        foreach (var test in assembly.Elements("collection").Elements("test"))
        {
            var actual = new Case((string)test.Attribute("type")!, (string)test.Attribute("method")!, (string)test.Attribute("name")!);
            if (!missing.Remove(actual))
            {
                throw new InvalidDataException($"Duplicate or unexpected test in {binary}: {actual}");
            }
            string? outcome = (string?)test.Attribute("result");
            if (outcome == "Pass")
            {
                passed++;
            }
            else if (outcome == "Skip" &&
                actual.Class == "DotnetTidy.IntegrationTests.Infrastructure.WindowsEnvironmentTests" &&
                (string?)test.Element("reason") == "Requires the disposable Windows registry observer.")
            {
                skipped++;
            }
            else
            {
                throw new InvalidDataException($"Unexpected {outcome} in {binary}: {actual.DisplayName}");
            }
        }
        if (missing.Count != 0)
        {
            throw new InvalidDataException($"Missing {missing.Count} tests from {binary}, including {missing.First().DisplayName}");
        }
        foreach (var collection in assembly.Elements("collection"))
        {
            int collectionPassed = collection.Elements("test").Count(t => (string?)t.Attribute("result") == "Pass");
            int collectionSkipped = collection.Elements("test").Count(t => (string?)t.Attribute("result") == "Skip");
            ValidateCounts(collection, collectionPassed, collectionSkipped);
        }
        ValidateCounts(assembly, passed, skipped);
        if (root.Descendants("test").Count() != passed + skipped || root.Descendants("failure").Any())
        {
            throw new InvalidDataException($"Inconsistent test results for {binary}.");
        }
        return assembly;
    }

    private static void ValidateCounts(XElement element, int passed, int skipped)
    {
        if ((int?)element.Attribute("failed") != 0 || (int?)element.Attribute("not-run") != 0 ||
            (int?)element.Attribute("passed") != passed || (int?)element.Attribute("skipped") != skipped ||
            (int?)element.Attribute("total") != passed + skipped)
        {
            throw new InvalidDataException($"Inconsistent {element.Name} counters for {element.Attribute("name")?.Value}.");
        }
    }
}

internal sealed class Coverage
{
    private readonly Dictionary<string, HashSet<string>> _modules = new(StringComparer.Ordinal);
    internal JsonObject Result { get; } = [];

    internal void Add(string project, string json)
    {
        var report = Object(JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }));
        // All three projects instrument Core. Other modules can differ between projects.
        if (!report.ContainsKey("DotnetTidy.Core.dll"))
        {
            throw new InvalidDataException($"Missing Core coverage for {project}.");
        }
        var names = report.Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        if (!_modules.TryAdd(project, names) && !_modules[project].SetEquals(names))
        {
            throw new InvalidDataException($"Incompatible modules for {project}.");
        }

        foreach (var (module, documents) in report)
        {
            if (!module.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Invalid module {module}.");
            }
            ValidateTree(Object(documents), 3);
            if (Result[module] is JsonObject previous)
            {
                Merge(previous, documents!.AsObject());
            }
            else
            {
                Result[module] = documents!.DeepClone();
            }
        }
    }

    private static JsonObject Object(JsonNode? node) =>
        node is JsonObject { Count: > 0 } obj && obj.All(p => !string.IsNullOrWhiteSpace(p.Key))
            ? obj : throw new InvalidDataException("Expected non-empty coverage object with named entries.");

    private static long Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<long>(out long n) && n >= 0
            ? n : throw new InvalidDataException("Invalid coverage counter or identity.");

    // Document -> type -> method -> line and branch records.
    private static void ValidateTree(JsonObject node, int depth)
    {
        if (depth > 0)
        {
            foreach (var child in node)
            {
                ValidateTree(Object(child.Value), depth - 1);
            }
            return;
        }

        var lines = Object(node["Lines"]);
        if (node.Count != 2 || node["Branches"] is not JsonArray branches)
        {
            throw new InvalidDataException("Invalid Coverlet method.");
        }
        foreach (var (line, hits) in lines)
        {
            if (!int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n <= 0 ||
                line != n.ToString(CultureInfo.InvariantCulture))
            {
                throw new InvalidDataException($"Invalid line {line}.");
            }
            Number(hits);
        }
        HashSet<long> ordinals = [];
        foreach (var item in branches)
        {
            var branch = Object(item);
            if (!ordinals.Add(Number(branch["Ordinal"])) ||
                !lines.ContainsKey(Number(branch["Line"]).ToString(CultureInfo.InvariantCulture)) ||
                branch["IsReachable"] is not JsonValue reachable || !reachable.TryGetValue<bool>(out _))
            {
                throw new InvalidDataException("Invalid Coverlet branch identity.");
            }
            Number(branch["Offset"]);
            Number(branch["EndOffset"]);
            Number(branch["Path"]);
            Number(branch["Hits"]);
        }
    }

    private static void Merge(JsonObject target, JsonObject source)
    {
        if (target.Count != source.Count)
        {
            throw new InvalidDataException("Incompatible coverage inventories.");
        }
        foreach (var (key, value) in source)
        {
            if (target[key] is not { } current)
            {
                throw new InvalidDataException($"Incompatible coverage location {key}.");
            }
            if (value is JsonObject child)
            {
                Merge(current.AsObject(), child);
            }
            else if (value is JsonArray branches)
            {
                var existing = current.AsArray().ToDictionary(b => Number(b!["Ordinal"]));
                if (branches.Count != existing.Count)
                {
                    throw new InvalidDataException("Mismatched Coverlet branch counts.");
                }
                foreach (var branch in branches)
                {
                    if (!existing.TryGetValue(Number(branch!["Ordinal"]), out var prior) || prior == null)
                    {
                        throw new InvalidDataException("Mismatched Coverlet branch ordinal.");
                    }
                    long hits = checked(Number(prior["Hits"]) + Number(branch["Hits"]));
                    prior["Hits"] = 0;
                    branch["Hits"] = 0;
                    if (!JsonNode.DeepEquals(prior, branch))
                    {
                        throw new InvalidDataException("Mismatched Coverlet branch identities.");
                    }
                    prior["Hits"] = hits;
                }
            }
            else
            {
                target[key] = checked(Number(current) + Number(value));
            }
        }
    }
}

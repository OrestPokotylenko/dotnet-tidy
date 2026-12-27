using System.Xml;
using System.Xml.Linq;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.Core.IO;
using NuGet.Packaging;
using NuGet.ProjectModel;

namespace DotnetTidy.Core.Analysis;

// Recognize the PackageReference restore writer's restricted XML structure.
// MSBuild still evaluates the imports. CheckGraphs independently checks what it actually imported.
internal static class GeneratedRestoreImports
{
    private const string Enabled = "'$(ExcludeRestorePackageImports)' != 'true'";
    private static readonly XNamespace _ns = "http://schemas.microsoft.com/developer/msbuild/2003";

    public static void Validate(EvaluatedProject project, IReadOnlyList<DependencyGraph> graphs,
        LockFile snapshot, CancellationToken ct)
    {
        foreach (var group in project.TargetFrameworks.GroupBy(item => item.Inputs!.ExtensionsDirectory, PathUtilities.Comparer))
        {
            string prefix = Path.Combine(group.Key, Path.GetFileName(project.Path));
            var frameworks = group.Select(item => item.TargetFramework).Distinct(StringComparer.Ordinal).ToArray();
            var applicable = graphs.Where(graph => frameworks.Contains(graph.TargetFramework, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (applicable.Length == 0 || applicable[0].PackageFolders.Count == 0)
            {
                throw new InvalidDataException("Missing package folders for generated restore imports.");
            }
            var folders = snapshot.PackageFolders.Select(folder => Path.TrimEndingDirectorySeparator(folder.Path)).ToArray();
            var ordered = OrderedImports(project, applicable, snapshot, folders, ct);
            var sdk = MSBuildInitializer.Instance ?? throw new InvalidOperationException("SDK unavailable.");
            int major = System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(sdk.MSBuildPath, "NuGet.Build.Tasks.dll")).Version!.Major;
            foreach (string extension in new[] { ".props", ".targets" })
            {
                ct.ThrowIfCancellationRequested();
                string path = prefix + ".nuget.g" + extension;
                using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                var root = XElement.Load(reader);
                void Require(bool valid)
                {
                    if (!valid)
                    {
                        throw new InvalidDataException($"Unsupported or inconsistent generated NuGet import '{path}'. Restore this context.");
                    }
                }

                Require(root.Name == _ns + "Project" && root.Attributes().All(a =>
                    a.IsNamespaceDeclaration || a.Name == "ToolsVersion" && a.Value == "14.0"));
                var elements = root.Elements().ToArray();
                int start = 0;
                if (extension == ".props")
                {
                    Require(elements.Length >= 2 && elements[0].Name == _ns + "PropertyGroup" &&
                        elements[1].Name == _ns + "ItemGroup" && elements.Take(2).All(e => Condition(e) == Enabled));
                    Dictionary<string, string> expected = new()
                    {
                        ["RestoreSuccess"] = "True",
                        ["RestoreTool"] = "NuGet",
                        ["ProjectAssetsFile"] = "$(MSBuildThisFileDirectory)" + Path.GetFileName(group.First().AssetsFilePath),
                        ["NuGetPackageRoot"] = folders[0],
                        ["NuGetPackageFolders"] = string.Join(';', folders),
                        ["NuGetProjectStyle"] = "PackageReference",
                        ["NuGetToolVersion"] = $"{major}.0.0"
                    };
                    foreach (var property in elements[0].Elements())
                    {
                        string name = property.Name.LocalName;
                        string value = property.Value;
                        if (name == "NuGetPackageRoot")
                        {
                            value = value.Replace("$(UserProfile)", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                                StringComparison.Ordinal);
                        }
                        Require(property.Name.Namespace == _ns && !property.HasElements &&
                            Condition(property) == $"'$({name})' == ''" && expected.Remove(name, out string? wanted) && wanted == value);
                    }
                    Require(expected.Count == 0);
                    var roots = elements[1].Elements().ToArray();
                    Require(roots.All(item => item.Name == _ns + "SourceRoot" && !item.HasElements &&
                        item.Attributes().Count() == 1 && item.Attribute("Include") != null) &&
                        roots.Select(item => Path.TrimEndingDirectorySeparator(item.Attribute("Include")!.Value))
                            .SequenceEqual(folders, PathUtilities.Comparer));
                    start = 2;
                }

                var expectedGroups = ordered.Where(pair => pair.Value.Any(file =>
                    file.EndsWith(extension, StringComparison.OrdinalIgnoreCase))).ToArray();
                var actualGroups = elements.Skip(start).ToArray();
                Require(actualGroups.Length == expectedGroups.Length);
                for (int i = 0; i < actualGroups.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var imports = actualGroups[i];
                    var (condition, files) = expectedGroups[i];
                    Require(imports.Name == _ns + "ImportGroup" && Condition(imports) == condition);
                    var expectedFiles = files.Where(file => file.EndsWith(extension, StringComparison.OrdinalIgnoreCase)).ToArray();
                    var actual = imports.Elements().ToArray();
                    if (expectedFiles.Length > 1 && (sdk.Version.Major != 10 || major != 7 ||
                        typeof(TopologicalSortUtility).Assembly.GetName().Version is not { Major: 8, Minor: 0 }))
                    {
                        throw new NotSupportedException("Unsupported package import ordering. Expected .NET 10, NuGet restore 7 and NuGet.Packaging 8.0.");
                    }
                    if (actual.Length != expectedFiles.Length)
                    {
                        throw new InvalidDataException($"Generated NuGet import count differs in '{path}' for {condition}.");
                    }
                    for (int j = 0; j < actual.Length; j++)
                    {
                        var import = actual[j];
                        string file = (string?)import.Attribute("Project") ?? "";
                        Require(import.Name == _ns + "Import" && !import.HasElements && import.Attributes().Count() == 2 &&
                            (string?)import.Attribute("Condition") == $"Exists('{file}')");
                        string resolved = file.Replace("$(UserProfile)",
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.Ordinal);
                        if (!PathUtilities.Comparer.Equals(resolved, expectedFiles[j]))
                        {
                            throw new InvalidDataException($"Generated NuGet import order or path differs in '{path}' at position {j + 1}. Expected '{expectedFiles[j]}', observed '{file}'.");
                        }
                    }
                }
            }
        }
    }

    // NuGet orders the whole target before filtering for the applicable build assets.
    // The dependency graph intentionally has different ordering and reachability semantics.
    private static List<KeyValuePair<string, List<string>>> OrderedImports(EvaluatedProject project,
        DependencyGraph[] graphs, LockFile snapshot, string[] folders, CancellationToken ct)
    {
        List<KeyValuePair<string, List<string>>> result = [];
        List<string> outer = [];
        bool firstFramework = true;
        if (project.OuterBuild is not null)
        {
            result.Add(new($"'$(TargetFramework)' == '' AND {Enabled}", outer));
        }

        foreach (var group in graphs.GroupBy(graph => graph.TargetFramework, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var target = snapshot.Targets.Single(item => string.IsNullOrEmpty(item.RuntimeIdentifier) &&
                item.TargetFramework.GetShortFolderName().Equals(group.Key, StringComparison.OrdinalIgnoreCase));
            var graph = group.Single(item => string.IsNullOrEmpty(item.RuntimeIdentifier));
            var ordered = TopologicalSortUtility.SortPackagesByDependencyOrder(target.Libraries,
                StringComparer.OrdinalIgnoreCase, library => library.Name ?? throw new InvalidDataException("Missing library name."),
                library => library.Dependencies.Select(dependency => dependency.Id).ToArray());
            if (ordered.Count != target.Libraries.Count)
            {
                throw new InvalidDataException("Cannot establish NuGet dependency order.");
            }

            List<string> inner = [];
            result.Add(new(project.OuterBuild is null ? Enabled : $"'$(TargetFramework)' == '{group.Key}' AND {Enabled}", inner));
            List<string> frameworkOuter = [];
            foreach (var library in ordered)
            {
                ct.ThrowIfCancellationRequested();
                if (library.Name is null || !graph.Nodes.TryGetValue(library.Name, out var node))
                {
                    throw new InvalidDataException("Missing graph node for generated NuGet import ordering.");
                }
                if (node.PackagePath is not { } package)
                {
                    continue;
                }

                void Append(IEnumerable<LockFileItem> assets, List<string> files)
                {
                    foreach (var asset in assets)
                    {
                        if (!asset.Path.EndsWith(".props", StringComparison.OrdinalIgnoreCase) &&
                            !asset.Path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        string relative = Path.Combine(package, asset.Path).Replace('/', Path.DirectorySeparatorChar);
                        string folder = folders.FirstOrDefault(root => File.Exists(Path.Combine(root, relative)))
                            ?? throw new InvalidDataException($"Missing generated NuGet import '{relative}'.");
                        files.Add(Path.Combine(folder == folders[0] ? "$(NuGetPackageRoot)" : folder, relative));
                    }
                }
                Append(library.Build, inner);
                if (project.OuterBuild is not null)
                {
                    Append(library.BuildMultiTargeting, frameworkOuter);
                }
            }
            if (firstFramework)
            {
                outer.AddRange(frameworkOuter);
                firstFramework = false;
            }
            else if (!outer.SequenceEqual(frameworkOuter, PathUtilities.Comparer))
            {
                throw new NotSupportedException("Cannot verify inconsistent outer package import sequences across frameworks.");
            }
        }
        return result;
    }

    private static string Condition(XElement item) =>
        item.Attributes().Count() == 1 ? ((string?)item.Attribute("Condition"))?.Trim() ?? "" : "";
}

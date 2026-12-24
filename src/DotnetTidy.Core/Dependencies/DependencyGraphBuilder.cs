using DotnetTidy.Core.Domain.Dependencies;
using NuGet.LibraryModel;
using NuGet.Packaging.Core;
using NuGet.ProjectModel;

namespace DotnetTidy.Core.Dependencies;

internal static class DependencyGraphBuilder
{
    public static IReadOnlyList<DependencyGraph> Build(LockFile lockFile)
    {
        return [.. lockFile.Targets.Select(
            target => BuildGraph(lockFile, target))];
    }

    private static DependencyGraph BuildGraph(
        LockFile lockFile,
        LockFileTarget target)
    {
        HashSet<string> directPackageIds =
            GetDirectPackageIds(lockFile, target);

        HashSet<string> directProjectPaths =
            GetDirectProjectPaths(lockFile, target);

        string projectDirectory = Path.GetDirectoryName(
            lockFile.PackageSpec?.RestoreMetadata?.ProjectPath
                ?? throw new InvalidDataException(
                    "Root project path is missing."))
            ?? throw new InvalidDataException(
                "Root project directory is missing.");

        Dictionary<string, DependencyNode> nodes =
            new(StringComparer.OrdinalIgnoreCase);

        string[] packageFolders = [.. lockFile.PackageFolders
            .Select(folder => folder.Path)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path))
            .Distinct(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)];

        List<DependencyEdge> edges = [];

        HashSet<string> targetLibraryIds = target.Libraries
            .Select(library => library.Name)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        HashSet<string> resolvedPackageIds = lockFile.Libraries
            .Where(library => GetDependencyType(library.Type) == DependencyType.Package)
            .Select(library => library.Name)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        ILookup<string, LockFileLibrary> libraries = lockFile.Libraries.ToLookup(
            library => library.Name,
            StringComparer.OrdinalIgnoreCase);

        foreach (LockFileTargetLibrary library in target.Libraries)
        {
            string id = library.Name
                ?? throw new InvalidDataException(
                    "Dependency name is missing.");

            string version = library.Version?.ToNormalizedString()
                ?? throw new InvalidDataException(
                    $"Version is missing for dependency '{id}'.");

            DependencyType type = GetDependencyType(library.Type);

            LockFileLibrary? resolvedLibrary = libraries[id]
                .SingleOrDefault(item =>
                    Equals(item.Version, library.Version));

            DependencyAssets assets =
                DependencyAssetsReader.Read(library, resolvedLibrary);

            bool isDirectDependency = type switch
            {
                DependencyType.Package =>
                    directPackageIds.Contains(id),

                DependencyType.Project =>
                    IsDirectProjectDependency(
                        resolvedLibrary,
                        directProjectPaths,
                        projectDirectory),

                _ => false
            };

            string? projectPath = type == DependencyType.Project
                ? GetProjectPath(resolvedLibrary, projectDirectory)
                : null;

            List<string>? omitted = null;
            foreach (PackageDependency dependency in library.Dependencies)
            {
                // NuGet can retain a package's declared dependency after the
                // dependency itself has been excluded from this restore graph.
                // Only resolved libraries are edges in the graph we analyze.
                if (!targetLibraryIds.Contains(dependency.Id))
                {
                    if (directPackageIds.Contains(dependency.Id) ||
                        (lockFile.Targets.Count == 1 &&
                         resolvedPackageIds.Contains(dependency.Id)))
                    {
                        throw new InvalidDataException(
                            $"Dependency '{id}' references missing dependency '{dependency.Id}'.");
                    }

                    (omitted ??= []).Add(dependency.Id);
                    continue;
                }

                edges.Add(new DependencyEdge(
                    SourceId: id,
                    TargetId: dependency.Id,
                    RequestedVersionRange:
                        dependency.VersionRange.ToNormalizedString()));
            }

            nodes.Add(
                id,
                new DependencyNode(
                    Id: id,
                    Version: version,
                    Type: type,
                    IsDirectDependency: isDirectDependency,
                    PackagePath: type == DependencyType.Package
                        ? resolvedLibrary?.Path
                        : null,
                    ProjectPath: projectPath,
                    Assets: assets,
                    OmittedDependencyIds: omitted is null ? [] :
                        [.. omitted.Order(StringComparer.Ordinal).Distinct(StringComparer.OrdinalIgnoreCase)]));
        }

        ValidateGraph(nodes, edges);

        return new DependencyGraph(
            TargetFramework: target.TargetFramework.GetShortFolderName(),
            RuntimeIdentifier: target.RuntimeIdentifier,
            PackageFolders: packageFolders,
            Nodes: nodes,
            Edges: edges);
    }

    private static DependencyType GetDependencyType(string? type)
    {
        return type switch
        {
            "package" => DependencyType.Package,
            "project" => DependencyType.Project,
            _ => DependencyType.Unknown
        };
    }

    private static HashSet<string> GetDirectPackageIds(
        LockFile lockFile,
        LockFileTarget target)
    {
        PackageSpec packageSpec = lockFile.PackageSpec
            ?? throw new InvalidDataException(
                "Package specification is missing.");

        TargetFrameworkInformation framework =
            packageSpec.TargetFrameworks.SingleOrDefault(
                item => item.FrameworkName.Equals(target.TargetFramework))
            ?? throw new InvalidDataException(
                $"Framework '{target.TargetFramework}' was not found.");

        return framework.Dependencies
            .Where(dependency =>
                dependency.LibraryRange.TypeConstraint ==
                LibraryDependencyTarget.Package)
            .Select(dependency => dependency.LibraryRange.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static HashSet<string> GetDirectProjectPaths(
        LockFile lockFile,
        LockFileTarget target)
    {
        ProjectRestoreMetadata restoreMetadata = lockFile.PackageSpec?.RestoreMetadata
            ?? throw new InvalidDataException(
                "Restore metadata is missing.");

        ProjectRestoreMetadataFrameworkInfo framework = restoreMetadata.TargetFrameworks
            .SingleOrDefault(item =>
                item.FrameworkName.Equals(target.TargetFramework))
            ?? throw new InvalidDataException(
                $"Framework '{target.TargetFramework}' was not found.");

        return framework.ProjectReferences
            .Select(reference => Path.GetFullPath(reference.ProjectPath))
            .ToHashSet(
                OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal);
    }

    private static bool IsDirectProjectDependency(
        LockFileLibrary? library,
        HashSet<string> directProjectPaths,
        string projectDirectory)
    {
        return directProjectPaths.Contains(
            GetProjectPath(library, projectDirectory));
    }

    private static string GetProjectPath(
        LockFileLibrary? library,
        string projectDirectory)
    {
        string projectPath = library?.MSBuildProject
            ?? throw new InvalidDataException(
                "Referenced project path is missing.");

        string normalizedPath = projectPath
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        return Path.GetFullPath(normalizedPath, projectDirectory);
    }

    private static void ValidateGraph(
        Dictionary<string, DependencyNode> nodes,
        List<DependencyEdge> edges)
    {
        foreach (DependencyEdge edge in edges)
        {
            if (!nodes.ContainsKey(edge.SourceId))
            {
                throw new InvalidDataException(
                    $"Dependency source '{edge.SourceId}' was not found.");
            }

            if (!nodes.ContainsKey(edge.TargetId))
            {
                throw new InvalidDataException(
                    $"Dependency '{edge.SourceId}' references " +
                    $"missing dependency '{edge.TargetId}'.");
            }
        }
    }
}

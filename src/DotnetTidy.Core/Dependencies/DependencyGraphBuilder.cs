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

        List<DependencyEdge> edges = [];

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

            nodes.Add(
                id,
                new DependencyNode(
                    Id: id,
                    Version: version,
                    Type: type,
                    IsDirectDependency: isDirectDependency,
                    Assets: assets));

            foreach (PackageDependency dependency in library.Dependencies)
            {
                edges.Add(new DependencyEdge(
                    SourceId: id,
                    TargetId: dependency.Id,
                    RequestedVersionRange:
                        dependency.VersionRange.ToNormalizedString()));
            }
        }

        ValidateGraph(nodes, edges);

        return new DependencyGraph(
            TargetFramework: target.TargetFramework.GetShortFolderName(),
            RuntimeIdentifier: target.RuntimeIdentifier,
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
        string projectPath = library?.MSBuildProject
            ?? throw new InvalidDataException(
                "Referenced project path is missing.");

        string normalizedPath = projectPath
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        string fullPath = Path.GetFullPath(
            normalizedPath,
            projectDirectory);

        return directProjectPaths.Contains(fullPath);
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

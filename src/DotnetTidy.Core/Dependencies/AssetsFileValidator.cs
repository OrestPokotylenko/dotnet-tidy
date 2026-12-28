using DotnetTidy.Core.Domain.Evaluation;
using NuGet.Frameworks;
using NuGet.LibraryModel;
using NuGet.ProjectModel;
using NuGet.Versioning;

namespace DotnetTidy.Core.Dependencies;

internal class AssetsFileValidator
{
    public static void Validate(
        LockFile lockFile,
        EvaluatedProject project)
    {
        PackageSpec packageSpec = lockFile.PackageSpec
            ?? throw new InvalidDataException(
                "Package specification is missing.");

        ValidateProjectPath(packageSpec, project);
        ValidateTargetFrameworks(packageSpec, project);
        ValidatePackageReferences(packageSpec, project);
        ValidateProjectReferences(packageSpec, project);
        ValidateCentralPackageVersions(packageSpec, project);
    }

    private static void ValidateProjectPath(
        PackageSpec packageSpec,
        EvaluatedProject project)
    {
        string restoredPath = packageSpec.RestoreMetadata?.ProjectPath
            ?? throw new InvalidDataException(
                "Restore project path is missing.");

        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.Equals(
            Path.GetFullPath(restoredPath),
            Path.GetFullPath(project.Path),
            comparison))
        {
            throw new InvalidDataException(
                $"Assets file belongs to a different project. Restored '{restoredPath}', evaluated '{project.Path}'.");
        }
    }

    private static void ValidateTargetFrameworks(
        PackageSpec packageSpec,
        EvaluatedProject project)
    {
        var restoredFrameworks = packageSpec.TargetFrameworks
            .Select(framework =>
                framework.FrameworkName.GetShortFolderName())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!restoredFrameworks.SetEquals(
            project.TargetFrameworks.Select(
                framework => framework.TargetFramework)))
        {
            throw new InvalidDataException(
                "Assets file target frameworks do not match " +
                "the evaluated project. Run 'dotnet restore'.");
        }
    }

    private static void ValidatePackageReferences(
        PackageSpec packageSpec,
        EvaluatedProject project)
    {
        foreach (EvaluatedTargetFramework framework in project.TargetFrameworks)
        {
            var targetFramework =
                NuGetFramework.ParseFolder(framework.TargetFramework);

            TargetFrameworkInformation restoredFramework =
                packageSpec.TargetFrameworks.Single(item =>
                    item.FrameworkName.Equals(targetFramework));

            var restoredPackages = restoredFramework.Dependencies
                .Where(dependency =>
                    dependency.LibraryRange.TypeConstraint ==
                    LibraryDependencyTarget.Package)
                .ToDictionary(
                    dependency => dependency.LibraryRange.Name,
                    StringComparer.OrdinalIgnoreCase);

            var evaluatedPackages = framework.PackageReferences
                .ToDictionary(
                    reference => reference.Id,
                    StringComparer.OrdinalIgnoreCase);

            if (!evaluatedPackages.Keys.ToHashSet(
                    StringComparer.OrdinalIgnoreCase)
                .SetEquals(restoredPackages.Keys))
            {
                throw new InvalidDataException(
                    $"Package references changed for " +
                    $"'{framework.TargetFramework}'. Run 'dotnet restore'.");
            }

            foreach (PackageReference reference in evaluatedPackages.Values)
            {
                string? requestedVersion =
                    GetRequestedVersion(reference, framework);

                if (string.IsNullOrWhiteSpace(requestedVersion))
                {
                    throw new InvalidDataException(
                        $"Cannot determine the requested version " +
                        $"of '{reference.Id}'.");
                }

                var evaluatedRange =
                    VersionRange.Parse(requestedVersion);

                VersionRange restoredRange =
                    restoredPackages[reference.Id].LibraryRange.VersionRange
                    ?? throw new InvalidDataException(
                        $"Restored version range is missing for '{reference.Id}'.");

                if (!evaluatedRange.Equals(restoredRange))
                {
                    throw new InvalidDataException(
                        $"Requested version of '{reference.Id}' changed. " +
                        "Run 'dotnet restore'.");
                }

                ValidatePackageMetadata(
                    reference,
                    restoredPackages[reference.Id]);
            }
        }
    }

    private static void ValidateProjectReferences(
        PackageSpec packageSpec,
        EvaluatedProject project)
    {
        ProjectRestoreMetadata restoreMetadata = packageSpec.RestoreMetadata
            ?? throw new InvalidDataException(
                "Restore metadata is missing.");

        StringComparer comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        foreach (EvaluatedTargetFramework framework in project.TargetFrameworks)
        {
            var targetFramework =
                NuGetFramework.ParseFolder(framework.TargetFramework);

            var restoredFramework = restoreMetadata.TargetFrameworks
                .SingleOrDefault(item =>
                    item.FrameworkName.Equals(targetFramework))
                ?? throw new InvalidDataException(
                    $"Restore framework '{framework.TargetFramework}' is missing.");

            var restoredReferences = restoredFramework.ProjectReferences
                .ToDictionary(
                    reference => Path.GetFullPath(reference.ProjectPath),
                    comparer);

            var evaluatedReferences = framework.ProjectReferences
                .Where(reference => reference.ReferenceOutputAssembly)
                .ToDictionary(
                    reference => Path.GetFullPath(reference.Path),
                    comparer);

            if (evaluatedReferences.Count != restoredReferences.Count)
            {
                throw new InvalidDataException(
                    $"Project references changed for " +
                    $"'{framework.TargetFramework}'. Run 'dotnet restore'.");
            }

            foreach ((string? path, ProjectReference? reference) in evaluatedReferences)
            {
                if (!restoredReferences.TryGetValue(path, out var restoredReference))
                {
                    throw new InvalidDataException(
                        $"Project reference '{path}' changed. " +
                        "Run 'dotnet restore'.");
                }

                ValidateProjectReferenceMetadata(
                    reference,
                    restoredReference);
            }
        }
    }

    private static string? GetRequestedVersion(
        PackageReference reference,
        EvaluatedTargetFramework framework)
    {
        if (!framework.ManagePackageVersionsCentrally ||
            reference.IsImplicitlyDefined)
        {
            return reference.Version;
        }

        if (!string.IsNullOrWhiteSpace(reference.VersionOverride))
        {
            if (!framework.CentralPackageVersionOverrideEnabled)
            {
                throw new InvalidDataException(
                    $"Version override is disabled for '{reference.Id}'.");
            }

            return reference.VersionOverride;
        }

        return framework.CentralPackageVersions
            .SingleOrDefault(version =>
                string.Equals(
                    version.Id,
                    reference.Id,
                    StringComparison.OrdinalIgnoreCase))
            ?.Version;
    }

    private static void ValidateCentralPackageVersions(
        PackageSpec packageSpec,
        EvaluatedProject project)
    {
        ProjectRestoreMetadata restoreMetadata = packageSpec.RestoreMetadata
            ?? throw new InvalidDataException(
                "Restore metadata is missing.");

        foreach (EvaluatedTargetFramework framework in project.TargetFrameworks)
        {
            if (framework.ManagePackageVersionsCentrally !=
                restoreMetadata.CentralPackageVersionsEnabled)
            {
                throw new InvalidDataException(
                    "Central package management settings changed. " +
                    "Run 'dotnet restore'.");
            }

            if (!framework.ManagePackageVersionsCentrally)
            {
                continue;
            }

            if (framework.CentralPackageTransitivePinningEnabled !=
                restoreMetadata.CentralPackageTransitivePinningEnabled ||
                framework.CentralPackageVersionOverrideEnabled ==
                restoreMetadata.CentralPackageVersionOverrideDisabled)
            {
                throw new InvalidDataException(
                    "Central package management settings changed. " +
                    "Run 'dotnet restore'.");
            }

            var targetFramework =
                NuGetFramework.ParseFolder(framework.TargetFramework);

            TargetFrameworkInformation restoredFramework = packageSpec.TargetFrameworks
                .Single(item => item.FrameworkName.Equals(targetFramework));

            var restoredVersions = restoredFramework.CentralPackageVersions
                .ToDictionary(
                    item => item.Key,
                    item => item.Value.VersionRange,
                    StringComparer.OrdinalIgnoreCase);

            if (framework.CentralPackageVersions.Count != restoredVersions.Count)
            {
                throw new InvalidDataException(
                    "Central package declarations changed. " +
                    "Run 'dotnet restore'.");
            }

            foreach (Domain.Evaluation.CentralPackageVersion reference in framework.CentralPackageVersions)
            {
                if (!restoredVersions.TryGetValue(
                        reference.Id, out VersionRange? restoredRange) ||
                    !VersionRange.Parse(reference.Version).Equals(restoredRange))
                {
                    throw new InvalidDataException(
                        $"Central package version of '{reference.Id}' changed. " +
                        "Run 'dotnet restore'.");
                }
            }
        }
    }
    private static void ValidatePackageMetadata(
        PackageReference reference,
        LibraryDependency restoredDependency)
    {
        LibraryIncludeFlags includeFlags = GetAssetFlags(
            reference.IncludeAssets,
            LibraryIncludeFlags.All);

        LibraryIncludeFlags excludeFlags = GetAssetFlags(
            reference.ExcludeAssets,
            LibraryIncludeFlags.None);

        LibraryIncludeFlags privateFlags = GetAssetFlags(
            reference.PrivateAssets,
            LibraryIncludeFlagUtils.DefaultSuppressParent);

        LibraryIncludeFlags effectiveFlags =
            includeFlags & ~excludeFlags;

        if (effectiveFlags != restoredDependency.IncludeType ||
            privateFlags != restoredDependency.SuppressParent)
        {
            throw new InvalidDataException(
                $"Asset metadata of '{reference.Id}' changed. " +
                "Run 'dotnet restore'.");
        }
    }

    private static LibraryIncludeFlags GetAssetFlags(
        string? value,
        LibraryIncludeFlags defaultFlags)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultFlags;
        }

        return LibraryIncludeFlagUtils.GetFlags(
            value.Split(
                ';',
                StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries));
    }

    private static void ValidateProjectReferenceMetadata(
        ProjectReference reference,
        ProjectRestoreReference restoredReference)
    {
        LibraryIncludeFlags includeFlags = GetAssetFlags(
            reference.IncludeAssets,
            LibraryIncludeFlags.All);

        LibraryIncludeFlags excludeFlags = GetAssetFlags(
            reference.ExcludeAssets,
            LibraryIncludeFlags.None);

        LibraryIncludeFlags privateFlags = GetAssetFlags(
            reference.PrivateAssets,
            LibraryIncludeFlagUtils.DefaultSuppressParent);

        if (includeFlags != restoredReference.IncludeAssets ||
            excludeFlags != restoredReference.ExcludeAssets ||
            privateFlags != restoredReference.PrivateAssets)
        {
            throw new InvalidDataException(
                $"Asset metadata of project reference '{reference.Path}' changed. " +
                "Run 'dotnet restore'.");
        }
    }
}

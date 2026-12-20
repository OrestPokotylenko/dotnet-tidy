using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.IO;

namespace DotnetTidy.Core.Classification;

internal static class DependencyDeclarationFactory
{
    public static DependencyDeclaration[] Create(
        EvaluatedTargetFramework evaluation)
    {
        return Create(evaluation.PackageReferences, evaluation.ProjectReferences);
    }

    public static DependencyDeclaration[] Create(
        IReadOnlyList<PackageReference> packages,
        IReadOnlyList<ProjectReference> projects)
    {
        List<DependencyDeclaration> declarations = [];
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (PackageReference reference in packages)
        {
            DependencyDeclarationIdentity identity = CreateIdentity(
                DependencyType.Package,
                reference.Id,
                reference.DefiningProjectPath,
                reference.DeclarationLocation,
                occurrences);
            declarations.Add(new DependencyDeclaration(
                reference.Id,
                DependencyType.Package,
                reference.DefiningProjectPath,
                reference.DeclarationLocation,
                reference.IsImplicitlyDefined,
                ProjectReference: null,
                identity));
        }

        foreach (ProjectReference reference in projects)
        {
            DependencyDeclarationIdentity identity = CreateIdentity(
                DependencyType.Project,
                reference.Path,
                reference.DefiningProjectPath,
                reference.DeclarationLocation,
                occurrences);
            declarations.Add(new DependencyDeclaration(
                reference.Path,
                DependencyType.Project,
                reference.DefiningProjectPath,
                reference.DeclarationLocation,
                IsImplicit: false,
                reference,
                identity));
        }

        return [.. declarations];
    }

    private static DependencyDeclarationIdentity CreateIdentity(
        DependencyType type,
        string id,
        string definingProjectPath,
        DependencyDeclarationLocation? location,
        Dictionary<string, int> occurrences)
    {
        string canonicalId = type == DependencyType.Project
            ? CanonicalizePath(id)
            : id.ToUpperInvariant();
        string definingPath = CanonicalizePath(definingProjectPath);
        string sourcePath = location is null ||
            string.IsNullOrWhiteSpace(location.FilePath)
            ? string.Empty
            : CanonicalizePath(location.FilePath);
        string unevaluatedInclude = location?.UnevaluatedInclude ?? string.Empty;
        string occurrenceKey = string.Join(
            "|",
            type,
            canonicalId,
            definingPath,
            sourcePath,
            location?.Line ?? 0,
            location?.Column ?? 0,
            unevaluatedInclude);
        occurrences.TryGetValue(occurrenceKey, out int occurrence);
        occurrences[occurrenceKey] = occurrence + 1;
        bool reliable = !string.IsNullOrWhiteSpace(definingPath) &&
                        !string.IsNullOrWhiteSpace(sourcePath) &&
                        location is { Line: > 0, Column: > 0 };

        return new DependencyDeclarationIdentity(
            type,
            canonicalId,
            definingPath,
            sourcePath,
            location?.Line ?? 0,
            location?.Column ?? 0,
            unevaluatedInclude,
            occurrence,
            reliable);
    }

    private static string CanonicalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string normalized = PathUtilities.Normalize(path);
        return OperatingSystem.IsWindows()
            ? normalized.ToUpperInvariant()
            : normalized;
    }
}

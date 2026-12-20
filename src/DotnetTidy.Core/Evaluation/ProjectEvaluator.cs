using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.IO;
using Microsoft.Build.Evaluation;

namespace DotnetTidy.Core.Evaluation;

internal static class ProjectEvaluator
{
    public static EvaluatedProject Evaluate(string projectPath)
    {
        string fullPath = Path.GetFullPath(projectPath);

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException(
                "Project file was not found.", fullPath);
        }

        using ProjectCollection collection = new();

        Project outerProject = collection.LoadProject(fullPath);
        string[] frameworks = GetTargetFrameworks(outerProject);
        List<EvaluatedTargetFramework> evaluatedFrameworks = [];

        foreach (string framework in frameworks)
        {
            Dictionary<string, string> frameworkProperties = new()
            {
                ["TargetFramework"] = framework
            };

            Project frameworkProject = collection.LoadProject(
                fullPath,
                frameworkProperties,
                toolsVersion: null);

            string runtimeIdentifier =
                frameworkProject.GetPropertyValue("RuntimeIdentifier");

            if (!string.IsNullOrWhiteSpace(runtimeIdentifier))
            {
                evaluatedFrameworks.Add(EvaluateFramework(frameworkProject));
                continue;
            }

            evaluatedFrameworks.Add(EvaluateFramework(frameworkProject));

            foreach (string declaredRuntimeIdentifier in GetRuntimeIdentifiers(
                         frameworkProject))
            {
                Dictionary<string, string> runtimeProperties = new(
                    frameworkProperties)
                {
                    ["RuntimeIdentifier"] = declaredRuntimeIdentifier
                };

                Project runtimeProject = collection.LoadProject(
                    fullPath,
                    runtimeProperties,
                    toolsVersion: null);

                evaluatedFrameworks.Add(EvaluateFramework(runtimeProject));
            }
        }

        EvaluatedOuterBuild? outerBuild = IsTrue(outerProject.GetPropertyValue("IsCrossTargetingBuild"))
            ? new(GetPackageReferences(outerProject), GetImports(outerProject))
            : null;
        return new EvaluatedProject(fullPath, evaluatedFrameworks, outerBuild);
    }

    private static string[] GetTargetFrameworks(Project project)
    {
        string frameworks = project.GetPropertyValue("TargetFrameworks");

        if (!string.IsNullOrWhiteSpace(frameworks))
        {
            return frameworks.Split(
                ';',
                StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries);
        }

        string framework = project.GetPropertyValue("TargetFramework");

        if (!string.IsNullOrWhiteSpace(framework))
        {
            return [framework];
        }

        throw new NotSupportedException(
            $"No target framework found in '{project.FullPath}'.");
    }

    private static EvaluatedTargetFramework EvaluateFramework(Project project)
    {
        return new EvaluatedTargetFramework(
            TargetFramework: project.GetPropertyValue("TargetFramework"),
            Configuration: project.GetPropertyValue("Configuration"),
            Platform: project.GetPropertyValue("Platform"),
            RuntimeIdentifier: GetOptionalProperty(
                project,
                "RuntimeIdentifier"),
            AssetsFilePath: project.GetPropertyValue("ProjectAssetsFile"),
            TargetPath: GetOptionalProperty(project, "TargetPath"),
            ManagePackageVersionsCentrally: IsTrue(
                project.GetPropertyValue("ManagePackageVersionsCentrally")),
            CentralPackageTransitivePinningEnabled: IsTrue(
                project.GetPropertyValue("CentralPackageTransitivePinningEnabled")),
            CentralPackageVersionOverrideEnabled: !string.Equals(
                project.GetPropertyValue("CentralPackageVersionOverrideEnabled"), "false", StringComparison.OrdinalIgnoreCase),
            PackageReferences: GetPackageReferences(project),
            ProjectReferences: GetProjectReferences(project),
            AssemblyReferences: GetAssemblyReferences(project),
            CentralPackageVersions: GetCentralPackageVersions(project),
            ImportedFiles: GetImports(project));
    }

    private static string[] GetImports(Project project)
    {
        return [.. project.Imports
            .Select(import => import.ImportedProject.FullPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(PathUtilities.Comparer)
            .OrderBy(path => path, StringComparer.Ordinal)];
    }

    private static string[] GetRuntimeIdentifiers(Project project)
    {
        return [.. project.GetPropertyValue("RuntimeIdentifiers")
            .Split(
                ';',
                StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static string? GetOptionalProperty(Project project, string name)
    {
        string value = project.GetPropertyValue(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static PackageReference[] GetPackageReferences(
    Project project)
    {
        return [.. project.GetItems("PackageReference")
            .Select(item => new PackageReference(
                Id: item.EvaluatedInclude,
                Version: GetOptionalMetadata(item, "Version"),
                VersionOverride: GetOptionalMetadata(item, "VersionOverride"),
                PrivateAssets: GetOptionalMetadata(item, "PrivateAssets"),
                IncludeAssets: GetOptionalMetadata(item, "IncludeAssets"),
                ExcludeAssets: GetOptionalMetadata(item, "ExcludeAssets"),
                DefiningProjectPath: item.GetMetadataValue("DefiningProjectFullPath"),
                IsImplicitlyDefined: IsTrue(
                    item.GetMetadataValue("IsImplicitlyDefined")),
                DeclarationLocation: GetDeclarationLocation(item)))];
    }

    private static ProjectReference[] GetProjectReferences(Project project)
    {
        return [.. project.GetItems("ProjectReference")
        .Select(item => new ProjectReference(
            Path: item.GetMetadataValue("FullPath"),
            DefiningProjectPath: item.GetMetadataValue("DefiningProjectFullPath"),
            ReferenceOutputAssembly: !string.Equals(
                item.GetMetadataValue("ReferenceOutputAssembly"),
                "false",
                StringComparison.OrdinalIgnoreCase),
            IncludeAssets: GetOptionalMetadata(item, "IncludeAssets"),
            ExcludeAssets: GetOptionalMetadata(item, "ExcludeAssets"),
            PrivateAssets: GetOptionalMetadata(item, "PrivateAssets"),
            DeclarationLocation: GetDeclarationLocation(item)))];
    }

    private static AssemblyReference[] GetAssemblyReferences(
        Project project)
    {
        return [.. project.GetItems("Reference")
            .Select(item => new AssemblyReference(
                Name: item.EvaluatedInclude,
                HintPath: GetOptionalMetadata(item, "HintPath"),
                DefiningProjectPath: item.GetMetadataValue("DefiningProjectFullPath")))];
    }

    private static bool IsTrue(string value)
    {
        return string.Equals(
            value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetOptionalMetadata(
        ProjectItem item,
        string name)
    {
        string value = item.GetMetadataValue(name);

        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static DependencyDeclarationLocation GetDeclarationLocation(
        ProjectItem item)
    {
        Microsoft.Build.Construction.ElementLocation location =
            item.Xml.Location;

        return new DependencyDeclarationLocation(
            location.File,
            location.Line,
            location.Column,
            item.UnevaluatedInclude,
            item.IsImported);
    }

    private static CentralPackageVersion[] GetCentralPackageVersions(
    Project project)
    {
        return [.. project.GetItems("PackageVersion")
        .Select(item => new CentralPackageVersion(
            Id: item.EvaluatedInclude,
            Version: item.GetMetadataValue("Version"),
            DefiningProjectPath: item.GetMetadataValue("DefiningProjectFullPath")))];
    }
}

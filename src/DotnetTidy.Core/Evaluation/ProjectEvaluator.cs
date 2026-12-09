using DotnetTidy.Core.Domain.Evaluation;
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

        Project project = collection.LoadProject(fullPath);

        string[] frameworks = GetTargetFrameworks(project);

        if (frameworks.Length == 1 &&
            string.Equals(
                project.GetPropertyValue("TargetFramework"),
                frameworks[0],
                StringComparison.OrdinalIgnoreCase))
        {
            return new EvaluatedProject(
                fullPath,
                [EvaluateFramework(project)]);
        }

        var evaluatedFrameworks =
            new EvaluatedTargetFramework[frameworks.Length];

        for (int i = 0; i < frameworks.Length; i++)
        {
            Dictionary<string, string> globalProperties = new()
            {
                ["TargetFramework"] = frameworks[i]
            };

            Project frameworkProject = collection.LoadProject(
                fullPath,
                globalProperties,
                toolsVersion: null);

            evaluatedFrameworks[i] = EvaluateFramework(frameworkProject);
        }

        return new EvaluatedProject(
            fullPath,
            evaluatedFrameworks);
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
            AssetsFilePath: project.GetPropertyValue("ProjectAssetsFile"),
            ManagePackageVersionsCentrally: IsTrue(
                project.GetPropertyValue("ManagePackageVersionsCentrally")),
            CentralPackageTransitivePinningEnabled: IsTrue(
                project.GetPropertyValue("CentralPackageTransitivePinningEnabled")),
            CentralPackageVersionOverrideEnabled: !string.Equals(
                project.GetPropertyValue("CentralPackageVersionOverrideEnabled"), "false", StringComparison.OrdinalIgnoreCase),
            PackageReferences: GetPackageReferences(project),
            ProjectReferences: GetProjectReferences(project),
            AssemblyReferences: GetAssemblyReferences(project),
            CentralPackageVersions: GetCentralPackageVersions(project));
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
                    item.GetMetadataValue("IsImplicitlyDefined"))))];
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
            PrivateAssets: GetOptionalMetadata(item, "PrivateAssets")))];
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

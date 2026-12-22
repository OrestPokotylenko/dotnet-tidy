using System.Xml.Linq;

namespace DotnetTidy.IntegrationTests.Infrastructure;

internal sealed class TemporaryProject
{
    private TemporaryProject(string directoryPath, string projectPath)
    {
        DirectoryPath = directoryPath;
        ProjectPath = projectPath;
    }

    public string DirectoryPath
    {
        get;
    }

    public string ProjectPath
    {
        get;
    }

    public string AssetsFilePath => Path.Combine(
        DirectoryPath,
        "obj",
        "project.assets.json");

    public static TemporaryProject Create(
        string workspacePath,
        string directoryName,
        XDocument project,
        IReadOnlyDictionary<string, string>? files = null)
    {
        string directoryPath = Path.Combine(workspacePath, directoryName);
        string projectPath = Path.Combine(
            directoryPath,
            $"{directoryName}.csproj");

        Directory.CreateDirectory(directoryPath);
        project.Save(projectPath);

        if (files is not null)
        {
            foreach ((string relativePath, string content) in files)
            {
                string filePath = Path.Combine(directoryPath, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                File.WriteAllText(filePath, content);
            }
        }

        return new TemporaryProject(directoryPath, projectPath);
    }

    internal static XDocument CreateProjectDocument(string targetFramework = "net10.0")
    {
        return new XDocument(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement(
                    "PropertyGroup",
                    new XElement("TargetFramework", targetFramework),
                    new XElement("NuGetAudit", "false"))));
    }

    internal static TemporaryProject CreateWithSource(
        TemporaryDotnetWorkspace workspace,
        string name,
        string source)
    {
        return TemporaryProject.Create(
            workspace.RootPath,
            name,
            CreateProjectDocument(),
            new Dictionary<string, string> { [$"{name}.cs"] = source });
    }

    internal static TemporaryProject CreateClassLibrary(
        TemporaryDotnetWorkspace workspace,
        string name,
        string source,
        string targetFramework = "net10.0")
    {
        return TemporaryProject.Create(
            workspace.RootPath,
            name,
            CreateProjectDocument(targetFramework),
            new Dictionary<string, string> { ["Marker.cs"] = source });
    }

    public static TemporaryProject CreatePackageProject(
        string workspacePath,
        string packageId,
        string packageVersion)
    {
        string directoryPath = Path.Combine(workspacePath, "PackageSource");
        string projectPath = Path.Combine(directoryPath, "PackageSource.csproj");

        Directory.CreateDirectory(directoryPath);

        XDocument project = new(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement(
                    "PropertyGroup",
                    new XElement("TargetFramework", "net10.0"),
                    new XElement("PackageId", packageId),
                    new XElement("PackageVersion", packageVersion),
                    new XElement("Authors", "DotnetTidy"),
                    new XElement("Description", "Integration test package."),
                    new XElement("NuGetAudit", "false"))));

        project.Save(projectPath);
        File.WriteAllText(
            Path.Combine(directoryPath, "PackageMarker.cs"),
            "namespace DotnetTidy.TestPackage; public sealed class PackageMarker { }");

        return new TemporaryProject(directoryPath, projectPath);
    }

    public static TemporaryProject CreateConsumerProject(
        string workspacePath,
        string packageId,
        string packageVersion)
    {
        string directoryPath = Path.Combine(workspacePath, "Consumer");
        string projectPath = Path.Combine(directoryPath, "Consumer.csproj");

        Directory.CreateDirectory(directoryPath);

        XDocument project = new(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement(
                    "PropertyGroup",
                    new XElement("TargetFramework", "net10.0"),
                    new XElement("NuGetAudit", "false"),
                    new XElement("RestorePackagesWithLockFile", "true")),
                new XElement(
                    "ItemGroup",
                    new XElement(
                        "PackageReference",
                        new XAttribute("Include", packageId),
                        new XAttribute("Version", packageVersion)))));

        project.Save(projectPath);
        File.WriteAllText(
            Path.Combine(directoryPath, "ConsumerMarker.cs"),
            "namespace DotnetTidy.TestConsumer; internal sealed class ConsumerMarker { }");

        return new TemporaryProject(directoryPath, projectPath);
    }
}

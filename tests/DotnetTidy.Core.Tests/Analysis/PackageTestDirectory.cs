using DotnetTidy.Core.Domain.Dependencies;

namespace DotnetTidy.Core.Tests.Analysis;

internal sealed class PackageTestDirectory : IDisposable
{
    internal string PackageFolder
    {
        get;
    } = Path.Combine(
        Path.GetTempPath(),
        "DotnetTidy.Core.Tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(PackageFolder))
        {
            Directory.Delete(PackageFolder, recursive: true);
        }
    }

    internal string CreateAsset(string packagePath, string name)
    {
        string path = Path.Combine(
            PackageFolder,
            packagePath,
            "1.0.0",
            "ref",
            "net10.0",
            name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return Path.GetFullPath(path);
    }

    internal string CreatePackageFile(string packagePath, string relativePath)
    {
        string path = Path.Combine(
            PackageFolder,
            packagePath,
            "1.0.0",
            relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return Path.GetFullPath(path);
    }

    internal DependencyGraph CreateGraph(
        IReadOnlyList<DependencyNode> nodes,
        IReadOnlyList<DependencyEdge>? edges = null)
    {
        return new DependencyGraph(
            "net10.0",
            RuntimeIdentifier: null,
            [PackageFolder],
            nodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase),
            edges ?? []);
    }
}

using DotnetTidy.Core.Domain.Discovery;
using Microsoft.VisualStudio.SolutionPersistence;
using Microsoft.VisualStudio.SolutionPersistence.Model;
using Microsoft.VisualStudio.SolutionPersistence.Serializer;

namespace DotnetTidy.Core.Discovery;

internal static class SolutionReader
{
    public static async Task<IReadOnlyList<string>> ReadProjectsAsync(
        string solutionPath,
        CancellationToken ct = default)
    {
        IReadOnlyList<SolutionProjectEntry> entries =
            await ReadProjectEntriesAsync(solutionPath, ct)
                .ConfigureAwait(false);

        return [.. entries
            .Where(entry => entry.IsSupported)
            .Select(entry => entry.Path)];
    }

    public static async Task<IReadOnlyList<SolutionProjectEntry>>
        ReadProjectEntriesAsync(
        string solutionPath,
        CancellationToken ct = default)
    {
        string fullPath = Path.GetFullPath(solutionPath);

        ISolutionSerializer serializer = SolutionSerializers.GetSerializerByMoniker(fullPath)
            ?? throw new NotSupportedException($"Unsupported solution format: {fullPath}");

        SolutionModel solution = await serializer
            .OpenAsync(fullPath, ct)
            .ConfigureAwait(false);

        string solutionDirectory =
            Path.GetDirectoryName(fullPath)
            ?? Path.GetPathRoot(fullPath)
            ?? throw new InvalidOperationException(
                "Could not determine the solution directory.");

        List<SolutionProjectEntry> projects = [];

        foreach (SolutionProjectModel project in solution.SolutionProjects)
        {
            ct.ThrowIfCancellationRequested();

            string normalizedPath = project.FilePath
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);

            string projectPath = Path.GetFullPath(
                normalizedPath,
                solutionDirectory);

            bool isSupported = Path.GetExtension(projectPath)
                .Equals(".csproj", StringComparison.OrdinalIgnoreCase);

            projects.Add(new SolutionProjectEntry(
                projectPath,
                isSupported));
        }

        return projects;
    }
}

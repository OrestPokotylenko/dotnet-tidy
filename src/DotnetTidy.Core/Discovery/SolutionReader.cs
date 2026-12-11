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

        List<string> projects = [];

        foreach (SolutionProjectModel project in solution.SolutionProjects)
        {
            ct.ThrowIfCancellationRequested();

            if (!Path.GetExtension(project.FilePath)
                .Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalizedPath = project.FilePath
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);

            string projectPath = Path.GetFullPath(
                normalizedPath,
                solutionDirectory);

            projects.Add(projectPath);
        }

        return projects;
    }
}

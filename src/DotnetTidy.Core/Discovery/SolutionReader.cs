using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Discovery;
using Microsoft.VisualStudio.SolutionPersistence;
using Microsoft.VisualStudio.SolutionPersistence.Model;
using Microsoft.VisualStudio.SolutionPersistence.Serializer;

namespace DotnetTidy.Core.Discovery;

internal sealed class SolutionReader
{
    private SolutionReader(string path)
    {
        SolutionPath = path;
    }

    public string SolutionPath
    {
        get;
    }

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

    public static Task<IReadOnlyList<SolutionProjectEntry>>
        ReadProjectEntriesAsync(
        string solutionPath,
        CancellationToken ct = default) => ReadProjectEntriesAsync(solutionPath, null, ct);

    public static async Task<IReadOnlyList<SolutionProjectEntry>> ReadProjectEntriesAsync(
        string solutionPath,
        IReadOnlyList<BuildContext>? requests,
        CancellationToken ct)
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

        var reader = new SolutionReader(fullPath);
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
                isSupported)
            {
                Mappings = requests?.Select(request => reader.Map(solution, project, request, projectPath)).ToArray() ?? []
            });
        }

        return projects;
    }

    private ProjectMapping Map(SolutionModel solution, SolutionProjectModel project, BuildContext request,
        string projectPath)
    {
        string? configuration = ResolveName(solution.BuildTypes, request.Configuration, false);
        string? platform = ResolveName(solution.Platforms, request.Platform, true);
        if (configuration is null || platform is null)
        {
            return ProjectMapping.Missing(projectPath, request, "Missing or ambiguous solution configuration or platform.");
        }

        var (type, target, build, _) = project.GetProjectConfiguration(configuration, platform);
        if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(target))
        {
            return ProjectMapping.Missing(projectPath, request, "No project mapping for this solution context.");
        }

        return build
            ? ProjectMapping.Candidate(SolutionPath, projectPath, request, new(configuration, platform), new(type, target))
            : ProjectMapping.Excluded(this, projectPath, request, new(configuration, platform), new(type, target));
    }

    internal static string? ResolveName(IEnumerable<string> names, string requested, bool platform)
    {
        string Normalize(string value) => platform && value.Equals("Any CPU", StringComparison.OrdinalIgnoreCase)
            ? "AnyCPU" : value;
        string[] matches = [.. names.Where(name => string.Equals(Normalize(name), Normalize(requested),
            StringComparison.OrdinalIgnoreCase))];
        return matches.Length == 1 ? matches[0] : null;
    }
}

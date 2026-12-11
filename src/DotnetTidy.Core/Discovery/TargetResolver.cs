using DotnetTidy.Core.Domain.Discovery;

namespace DotnetTidy.Core.Discovery;

internal sealed class TargetResolver
{
    public static ResolvedTarget Resolve(
        string workingDirectory,
        string? projectPath = null,
        string? solutionPath = null)
    {
        if (projectPath is not null && solutionPath is not null)
        {
            throw new ArgumentException(
                "Project and solution cannot be specified together.");
        }

        if (projectPath is not null)
        {
            return ResolveExplicit(
                workingDirectory,
                projectPath,
                TargetType.Project);
        }

        if (solutionPath is not null)
        {
            return ResolveExplicit(
                workingDirectory,
                solutionPath,
                TargetType.Solution);
        }

        return Discover(workingDirectory);
    }

    private static ResolvedTarget ResolveExplicit(
        string workingDirectory,
        string path,
        TargetType type)
    {
        string fullPath = Path.GetFullPath(path, workingDirectory);

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException(
                "Target file was not found.", fullPath);
        }

        var extension = Path.GetExtension(fullPath);

        bool valid = type switch
        {
            TargetType.Project =>
                extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase),

            TargetType.Solution =>
                extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase),

            _ => false
        };

        if (!valid)
        {
            throw new ArgumentException(
                $"Unsupported file extension: {extension}");
        }

        return new ResolvedTarget(fullPath, type);
    }

    private static ResolvedTarget Discover(string workingDirectory)
    {
        string? solution = null;
        string? project = null;
        bool multipleProjects = false;

        foreach (string file in Directory.EnumerateFiles(workingDirectory))
        {
            string extension = Path.GetExtension(file);

            if (extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                if (solution is not null)
                {
                    throw new InvalidOperationException(
                        "Multiple solutions found. Specify one using --solution.");
                }

                solution = file;
            }
            else if (extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                if (project is not null)
                {
                    multipleProjects = true;
                }
                else
                {
                    project = file;
                }
            }
        }

        if (solution is not null)
        {
            return new ResolvedTarget(solution, TargetType.Solution);
        }

        if (multipleProjects)
        {
            throw new InvalidOperationException(
                "Multiple projects found. Specify one using --project.");
        }

        if (project is not null)
        {
            return new ResolvedTarget(project, TargetType.Project);
        }

        throw new InvalidOperationException(
            "No project or solution was found.");
    }
}

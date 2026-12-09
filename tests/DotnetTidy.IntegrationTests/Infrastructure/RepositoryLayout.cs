namespace DotnetTidy.IntegrationTests.Infrastructure;

internal static class RepositoryLayout
{
    private const string SolutionFileName = "DotnetTidy.slnx";

    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, SolutionFileName)))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not find the repository root containing '{SolutionFileName}'.");
    }
}

namespace DotnetTidy.IntegrationTests.Infrastructure;

internal static class SdkTempPath
{
    // NuGet and MSBuild also parse paths derived from the project directory.
    // Escaping command-line properties cannot protect those paths.
    internal static string Root { get; } = SelectRoot();

    internal static string CreateScratchDirectory()
    {
        if (Root == Path.GetTempPath())
        {
            return Directory.CreateTempSubdirectory("tidy-").FullName;
        }

        string path = Path.Combine(Root, $"tidy-{Guid.NewGuid():N}");
        return OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(path).FullName
            : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
    }

    private static string SelectRoot()
    {
        string temp = Path.GetTempPath();
        if (temp.IndexOfAny([',', ';', '%']) < 0)
        {
            return temp;
        }

        string fallback = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp")
            : "/tmp";
        if (!Path.IsPathFullyQualified(fallback) || fallback.IndexOfAny([',', ';', '%']) >= 0)
        {
            throw new IOException("Set a temporary directory without commas, semicolons or percent signs for SDK tests.");
        }
        return fallback;
    }
}

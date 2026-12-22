namespace DotnetTidy.IntegrationTests.Infrastructure;

internal static class SdkTempPath
{
    // NuGet and MSBuild also parse paths derived from the project directory.
    // Escaping command-line properties cannot protect those paths.
    internal static string Root { get; } = SelectRoot();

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

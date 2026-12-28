namespace DotnetTidy.IntegrationTests.Infrastructure;

internal static class SdkTempPath
{
    // NuGet and MSBuild also parse paths derived from the project directory.
    // Escaping command-line properties cannot protect those paths.
    static SdkTempPath()
    {
        string temp = Path.GetTempPath();
        string physical = ResolveDirectory(new DirectoryInfo(temp));
        RequiresTempOverride = HasUnsafeCharacters(temp) || HasUnsafeCharacters(physical);
        Root = RequiresTempOverride ? GetFallback() : physical;
    }

    internal static bool RequiresTempOverride
    {
        get;
    }

    internal static string Root
    {
        get;
    }

    // On macOS an ancestor such as /var can be a link. Use the same physical
    // workspace path that child processes see as their working directory.
    internal static string ResolveDirectory(DirectoryInfo directory)
    {
        if (directory.Parent is not { } parent)
        {
            return directory.FullName;
        }

        string path = Path.Combine(ResolveDirectory(parent), directory.Name);
        return Directory.Exists(path)
            ? Directory.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path
            : path;
    }

    private static bool HasUnsafeCharacters(string path) => path.IndexOfAny([',', ';', '%']) >= 0;

    private static string GetFallback()
    {
        string fallback = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp")
            : ResolveDirectory(new DirectoryInfo("/tmp"));
        if (!Path.IsPathFullyQualified(fallback) || HasUnsafeCharacters(fallback))
        {
            throw new IOException("Set a temporary directory without commas, semicolons or percent signs for SDK tests.");
        }
        return fallback;
    }
}

namespace DotnetTidy.Core.IO;

internal static class PathUtilities
{
    public static StringComparer Comparer
    {
        get;
    } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public static string Normalize(string path, string? basePath = null)
    {
        string normalizedSeparators = path
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        return basePath is null
            ? Path.GetFullPath(normalizedSeparators)
            : Path.GetFullPath(normalizedSeparators, basePath);
    }
}

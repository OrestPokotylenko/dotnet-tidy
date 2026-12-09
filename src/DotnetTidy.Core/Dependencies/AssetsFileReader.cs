using NuGet.Common;
using NuGet.ProjectModel;

namespace DotnetTidy.Core.Dependencies;

internal static class AssetsFileReader
{
    public static LockFile Read(string assetsFilePath)
    {
        string fullPath = Path.GetFullPath(assetsFilePath);

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException(
                "Assets file was not found. Run 'dotnet restore'.",
                fullPath);
        }

        LockFile lockFile = new LockFileFormat().Read(fullPath);

        if (lockFile.Targets.Count == 0)
        {
            throw new InvalidDataException(
                $"No dependency targets found in '{fullPath}'.");
        }

        ValidateRestoreErrors(lockFile);

        return lockFile;
    }

    private static void ValidateRestoreErrors(LockFile lockFile)
    {
        foreach (IAssetsLogMessage? message in lockFile.LogMessages)
        {
            if (message.Level == LogLevel.Error)
            {
                throw new InvalidDataException(
                    $"Restore failed ({message.Code}): {message.Message}. " +
                    "Resolve restore errors and run 'dotnet restore'.");
            }
        }
    }
}

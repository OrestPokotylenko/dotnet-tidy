using System.Text.Json;
using NuGet.Common;
using NuGet.ProjectModel;

namespace DotnetTidy.Core.Dependencies;

internal static class AssetsFileReader
{
    public static LockFile Read(string assetsFilePath) => Read(assetsFilePath, false, out _);

    public static LockFile Read(string assetsFilePath, bool fingerprint, out string digest)
    {
        string fullPath = Path.GetFullPath(assetsFilePath);

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException(
                "Assets file was not found. Run 'dotnet restore'.",
                fullPath);
        }

        byte[] snapshot = File.ReadAllBytes(fullPath);
        digest = fingerprint ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(snapshot)) : string.Empty;
        using MemoryStream stream = new(snapshot, writable: false);
        LockFile lockFile = new LockFileFormat().Read(stream, fullPath);

        if (lockFile.Targets.Count == 0)
        {
            throw new InvalidDataException(
                $"No dependency targets found in '{fullPath}'.");
        }

        ValidateRestoreErrors(lockFile);

        try
        {
            RestoredPackageAssets.Apply(snapshot, lockFile.PackageSpec
                ?? throw new InvalidDataException("Package specification is missing."));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                $"Invalid or duplicate restore metadata in '{fullPath}'. Run 'dotnet restore'.", exception);
        }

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

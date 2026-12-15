using DotnetTidy.Core.Domain.Analysis;
using Microsoft.Build.Locator;

namespace DotnetTidy.Core.Evaluation;

public static class MSBuildInitializer
{
    private static readonly object _lock = new();
    private static MSBuildInstanceInfo? _instance;

    internal static MSBuildInstanceInfo? Instance
    {
        get
        {
            lock (_lock)
            {
                return _instance;
            }
        }
    }

    public static void Initialize(string targetPath)
    {
        lock (_lock)
        {
            if (MSBuildLocator.IsRegistered)
            {
                return;
            }

            string workingDirectory =
                Path.GetDirectoryName(Path.GetFullPath(targetPath))!;

            VisualStudioInstanceQueryOptions options = new()
            {
                DiscoveryTypes = DiscoveryType.DotNetSdk,
                WorkingDirectory = workingDirectory
            };

            VisualStudioInstance instance =
                MSBuildLocator.QueryVisualStudioInstances(options)
                    .FirstOrDefault()
                ?? throw new InvalidOperationException(
                    "No compatible .NET SDK was found.");

            MSBuildLocator.RegisterInstance(instance);

            _instance = new MSBuildInstanceInfo(
                instance.Name,
                instance.MSBuildPath,
                instance.Version);
        }
    }

    internal static void EnsureInitialized()
    {
        if (!MSBuildLocator.IsRegistered)
        {
            throw new InvalidOperationException(
                "MSBuild must be initialized before project analysis.");
        }
    }
}

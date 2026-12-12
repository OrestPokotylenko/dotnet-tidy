using Microsoft.Build.Locator;

namespace DotnetTidy.Core.Evaluation;

public static class MSBuildInitializer
{
    public static void Initialize(string targetPath)
    {
        if (MSBuildLocator.IsRegistered)
        {
            throw new InvalidOperationException(
                "MSBuild is already registered.");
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

        Console.WriteLine($"SDK path: {instance.MSBuildPath}");
        Console.WriteLine($"Instance version: {instance.Version}");

        MSBuildLocator.RegisterInstance(instance);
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

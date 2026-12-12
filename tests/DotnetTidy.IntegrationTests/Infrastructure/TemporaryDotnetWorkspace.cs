using System.Xml.Linq;

namespace DotnetTidy.IntegrationTests.Infrastructure;

internal sealed class TemporaryDotnetWorkspace : IDisposable
{
    private readonly TemporaryDirectory _temporaryDirectory = new();

    public TemporaryDotnetWorkspace()
    {
        FeedPath = Path.Combine(RootPath, "feed");
        PackageCachePath = Path.Combine(RootPath, "packages");
        CliHomePath = Path.Combine(RootPath, "dotnet-home");
        HttpCachePath = Path.Combine(RootPath, "http-cache");
        NuGetConfigPath = Path.Combine(RootPath, "NuGet.config");

        Directory.CreateDirectory(FeedPath);
        Directory.CreateDirectory(PackageCachePath);
        Directory.CreateDirectory(CliHomePath);
        Directory.CreateDirectory(HttpCachePath);

        File.Copy(
            Path.Combine(RepositoryLayout.Root, "global.json"),
            Path.Combine(RootPath, "global.json"));

        WriteNuGetConfig();
    }

    public string RootPath => _temporaryDirectory.Path;

    public string FeedPath
    {
        get;
    }

    public string PackageCachePath
    {
        get;
    }

    public string CliHomePath
    {
        get;
    }

    public string HttpCachePath
    {
        get;
    }

    public string NuGetConfigPath
    {
        get;
    }

    public IReadOnlyDictionary<string, string> EnvironmentVariables =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DOTNET_CLI_HOME"] = CliHomePath,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["NUGET_HTTP_CACHE_PATH"] = HttpCachePath,
            ["NUGET_PACKAGES"] = PackageCachePath
        };

    public async Task CreatePackageAsync(
        TemporaryProject packageProject,
        CancellationToken ct = default)
    {
        DotnetCommandResult restore = await DotnetCommand.RunAsync(
            RootPath,
            [
                "restore",
                packageProject.ProjectPath,
                "--configfile",
                NuGetConfigPath,
                "--packages",
                PackageCachePath,
                "--no-cache"
            ],
            EnvironmentVariables,
            ct);

        restore.EnsureSuccess();

        DotnetCommandResult pack = await DotnetCommand.RunAsync(
            RootPath,
            [
                "pack",
                packageProject.ProjectPath,
                "--configuration",
                "Release",
                "--no-restore",
                "--output",
                FeedPath
            ],
            EnvironmentVariables,
            ct);

        pack.EnsureSuccess();
    }

    public Task<DotnetCommandResult> RestoreAsync(
        TemporaryProject project,
        CancellationToken ct = default)
    {
        return DotnetCommand.RunAsync(
            RootPath,
            [
                "restore",
                project.ProjectPath,
                "--configfile",
                NuGetConfigPath,
                "--packages",
                PackageCachePath,
                "--no-cache",
                "--force-evaluate"
            ],
            EnvironmentVariables,
            ct);
    }

    public Task<DotnetCommandResult> BuildAsync(
        TemporaryProject project,
        CancellationToken ct = default)
    {
        return DotnetCommand.RunAsync(
            RootPath,
            [
                "build",
                project.ProjectPath,
                "--configuration",
                "Release",
                "--no-restore"
            ],
            EnvironmentVariables,
            ct);
    }

    public void Dispose()
    {
        _temporaryDirectory.Dispose();
    }

    private void WriteNuGetConfig()
    {
        XDocument configuration = new(
            new XElement(
                "configuration",
                new XElement(
                    "packageSources",
                    new XElement("clear"),
                    new XElement(
                        "add",
                        new XAttribute("key", "integration-tests"),
                        new XAttribute("value", FeedPath)))));

        configuration.Save(NuGetConfigPath);
    }
}

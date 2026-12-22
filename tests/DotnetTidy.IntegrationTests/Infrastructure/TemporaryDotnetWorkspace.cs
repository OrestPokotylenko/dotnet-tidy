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

    public IReadOnlyDictionary<string, string> EnvironmentVariables
    {
        get
        {
            Dictionary<string, string> environment = new(StringComparer.OrdinalIgnoreCase)
            {
                ["DOTNET_CLI_HOME"] = CliHomePath,
                ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                ["DOTNET_NOLOGO"] = "1",
                ["NUGET_HTTP_CACHE_PATH"] = HttpCachePath,
                ["NUGET_PACKAGES"] = PackageCachePath
            };
            if (SdkTempPath.Root != Path.GetTempPath())
            {
                environment["TEMP"] = environment["TMP"] = environment["TMPDIR"] = RootPath;
            }
            return environment;
        }
    }

    // ArgumentList handles spaces, but MSBuild also splits -p values on commas and semicolons.
    internal static string RestoreProperty(string name, string path) =>
        $"-p:{name}={path.Replace("%", "%25", StringComparison.Ordinal)
            .Replace(",", "%2C", StringComparison.Ordinal)
            .Replace(";", "%3B", StringComparison.Ordinal)}";

    public async Task CreatePackageAsync(
        TemporaryProject packageProject,
        CancellationToken ct = default)
    {
        DotnetCommandResult pack = await DotnetCommand.RunAsync(
            RootPath,
            [
                "pack",
                packageProject.ProjectPath,
                "--configuration",
                "Release",
                RestoreProperty("RestoreConfigFile", NuGetConfigPath),
                RestoreProperty("RestorePackagesPath", PackageCachePath),
                "-p:RestoreNoCache=true",
                "-p:RestoreNoHttpCache=true",
                "--output",
                FeedPath
            ],
            EnvironmentVariables,
            ct);

        pack.EnsureSuccess();
    }

    public Task RestoreSuccessfullyAsync(TemporaryProject project) =>
        RestoreSuccessfullyAsync(project.ProjectPath);

    public async Task RestoreSuccessfullyAsync(string projectOrSolution)
    {
        DotnetCommandResult restore = await RestoreAsync(projectOrSolution, TestContext.Current.CancellationToken);
        restore.EnsureSuccess();
    }

    public Task<DotnetCommandResult> RestoreAsync(
        TemporaryProject project,
        CancellationToken ct = default) =>
        RestoreAsync(project.ProjectPath, ct);

    private Task<DotnetCommandResult> RestoreAsync(string projectOrSolution, CancellationToken ct)
    {
        return DotnetCommand.RunAsync(
            RootPath,
            [
                "restore",
                projectOrSolution,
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

    public async Task RestoreAndBuildAsync(TemporaryProject project, CancellationToken ct)
    {
        DotnetCommandResult build = await DotnetCommand.RunAsync(
            RootPath,
            [
                "build", project.ProjectPath, "--configuration", "Release",
                RestoreProperty("RestoreConfigFile", NuGetConfigPath),
                RestoreProperty("RestorePackagesPath", PackageCachePath),
                "-p:RestoreNoCache=true",
                "-p:RestoreForceEvaluate=true"
            ],
            EnvironmentVariables,
            ct);
        build.EnsureSuccess();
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

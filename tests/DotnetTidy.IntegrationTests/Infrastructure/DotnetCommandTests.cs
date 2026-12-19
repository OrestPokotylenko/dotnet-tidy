using System.Diagnostics;

namespace DotnetTidy.IntegrationTests.Infrastructure;

public sealed class DotnetCommandTests
{
    private const string Setting = "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateStartInfo_ProtectsChildWithoutChangingCallerOrParent(bool overrideSetting)
    {
        using TemporaryDotnetWorkspace workspace = new();
        Dictionary<string, string> environment = new(workspace.EnvironmentVariables, StringComparer.OrdinalIgnoreCase);
        if (overrideSetting)
        {
            environment[Setting] = "true";
        }

        Dictionary<string, string> original = new(environment);
        string? inherited = Environment.GetEnvironmentVariable(Setting);
        string? parentHome = Environment.GetEnvironmentVariable("DOTNET_CLI_HOME");

        ProcessStartInfo child = DotnetCommand.CreateStartInfo(workspace.RootPath, ["restore"], environment);

        Assert.Equal("false", child.Environment[Setting]);
        Assert.Equal(workspace.CliHomePath, child.Environment["DOTNET_CLI_HOME"]);
        Assert.Equal(workspace.PackageCachePath, child.Environment["NUGET_PACKAGES"]);
        Assert.Equal(workspace.HttpCachePath, child.Environment["NUGET_HTTP_CACHE_PATH"]);
        Assert.Equal(original, environment);
        Assert.Equal(inherited, Environment.GetEnvironmentVariable(Setting));
        Assert.Equal(parentHome, Environment.GetEnvironmentVariable("DOTNET_CLI_HOME"));
    }
}

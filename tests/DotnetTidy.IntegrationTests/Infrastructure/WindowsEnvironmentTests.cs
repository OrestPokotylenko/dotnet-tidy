namespace DotnetTidy.IntegrationTests.Infrastructure;

public sealed class WindowsEnvironmentTests
{
    public static bool IsDisposableWindowsRunner =>
        OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("DOTNET_TIDY_VERIFY_WINDOWS") == "1";

    [Fact(SkipUnless = nameof(IsDisposableWindowsRunner), Skip = "Requires the disposable Windows registry observer.")]
    public async Task FreshWorkspaces_RestoreRepeatedlyAndInParallel()
    {
        Assert.Equal("true", Environment.GetEnvironmentVariable("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"));
        await Task.WhenAll(RestoreTwiceAsync(), RestoreTwiceAsync());

        static async Task RestoreTwiceAsync()
        {
            using TemporaryDotnetWorkspace workspace = new();
            TemporaryProject project = TemporaryProject.CreatePackageProject(workspace.RootPath, "Example", "1.0.0");
            Dictionary<string, string> environment = new(workspace.EnvironmentVariables)
            {
                ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "true"
            };

            for (int i = 0; i < 2; i++)
            {
                DotnetCommandResult result = await DotnetCommand.RunAsync(
                    workspace.RootPath,
                    ["restore", project.ProjectPath, "--configfile", workspace.NuGetConfigPath],
                    environment,
                    TestContext.Current.CancellationToken);
                result.EnsureSuccess();
            }
        }
    }

    [Fact(SkipUnless = nameof(IsDisposableWindowsRunner), Skip = "Requires the disposable Windows registry observer.")]
    public async Task FreshWorkspaces_ExerciseFailureCancellationAndTimeout()
    {
        using TemporaryDotnetWorkspace failed = new();
        DotnetCommandResult result = await DotnetCommand.RunAsync(
            failed.RootPath, ["restore", "missing.csproj"], failed.EnvironmentVariables, TestContext.Current.CancellationToken);
        Assert.NotEqual(0, result.ExitCode);

        using TemporaryDotnetWorkspace cancelled = new();
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        Task<DotnetCommandResult> restore = DotnetCommand.RunAsync(
            cancelled.RootPath, ["restore"], cancelled.EnvironmentVariables, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore);

        using TemporaryDotnetWorkspace timedOut = new();
        await Assert.ThrowsAsync<TimeoutException>(() => DotnetCommand.RunAsync(
            timedOut.RootPath, ["restore"], timedOut.EnvironmentVariables,
            TimeSpan.FromMilliseconds(1), TestContext.Current.CancellationToken));
    }
}

using System.CommandLine;
using DotnetTidy.Cli.Commands;

namespace DotnetTidy.Cli.Tests.Commands;

public sealed class TidyCommandTests
{
    [Fact]
    public async Task InvokeAsync_WithoutOptions_PrintsTidyPlaceholder()
    {
        CommandResult result = await InvokeAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Running placeholder command: tidy", result.Output);
        Assert.Contains("Target: current directory", result.Output);
        Assert.Empty(result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithCheck_PrintsCheckPlaceholder()
    {
        CommandResult result = await InvokeAsync("--check");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Running placeholder command: check", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithDiff_PrintsDiffPlaceholder()
    {
        CommandResult result = await InvokeAsync("--diff");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Running placeholder command: diff", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithProject_PrintsProjectTarget()
    {
        CommandResult result = await InvokeAsync(
            "--project",
            "src/App/App.csproj");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Target project: src/App/App.csproj", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithSolution_PrintsSolutionTarget()
    {
        CommandResult result = await InvokeAsync(
            "--solution",
            "App.slnx");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Target solution: App.slnx", result.Output);
    }

    [Theory]
    [InlineData("--verbose")]
    [InlineData("-v")]
    public async Task InvokeAsync_WithVerbose_PrintsVerboseMessage(
        string option)
    {
        CommandResult result = await InvokeAsync(option);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Verbose output enabled.", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithConflictingModes_ReturnsError()
    {
        CommandResult result = await InvokeAsync("--check", "--diff");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "--check and --diff cannot be used together.",
            result.Error);
        Assert.DoesNotContain("Running placeholder command", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithConflictingTargets_ReturnsError()
    {
        CommandResult result = await InvokeAsync(
            "--project",
            "App.csproj",
            "--solution",
            "App.slnx");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "--project and --solution cannot be used together.",
            result.Error);
        Assert.DoesNotContain("Running placeholder command", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithUnknownOption_ReturnsError()
    {
        CommandResult result = await InvokeAsync("--unknown");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "Unrecognized command or argument '--unknown'.",
            result.Error);
        Assert.DoesNotContain("Running placeholder command", result.Output);
    }

    private static async Task<CommandResult> InvokeAsync(
        params string[] arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var configuration = new InvocationConfiguration
        {
            Output = output,
            Error = error
        };

        int exitCode = await TidyCommand.Create()
            .Parse(arguments)
            .InvokeAsync(configuration);

        return new CommandResult(
            exitCode,
            output.ToString(),
            error.ToString());
    }

    private sealed record CommandResult(
        int ExitCode,
        string Output,
        string Error);
}

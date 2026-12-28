using System.CommandLine;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Cli.Tests.Infrastructure;
using DotnetTidy.Core.Discovery;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Discovery;
using static DotnetTidy.Cli.Tests.Infrastructure.AnalysisResultTestData;

namespace DotnetTidy.Cli.Tests.Commands;

public sealed class TidyCommandTests
{
    [Theory]
    [InlineData("")]
    [InlineData("Debug")]
    [InlineData("Debug| ")]
    [InlineData("|x64")]
    [InlineData("A|B|C")]
    public async Task InvalidContextIsRejected(string value)
    {
        using TidyCommandTestContext invocation = new();
        var result = await invocation.InvokeAsync((_, _, _) => throw new InvalidOperationException(), false, "--context", value);
        Assert.Equal(1, result.ExitCode);
    }

    [Theory]
    [InlineData("--context", "Debug|AnyCPU", "--context")]
    [InlineData("--context", "--context", "Debug|AnyCPU")]
    [InlineData("--context", "Debug|AnyCPU", "--context", "--diff")]
    [InlineData("--context", "Debug|AnyCPU", "--context", "")]
    [InlineData("--context", "Debug|AnyCPU", "--context", "  ")]
    public async Task EachContextRequiresItsOwnPair(params string[] args)
    {
        using TidyCommandTestContext invocation = new();
        var result = await invocation.InvokeAsync((_, _, _) => throw new InvalidOperationException(), false, args);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("--context", result.Error);
    }

    [Fact]
    public async Task ExplicitContextsPreserveCustomNamesAndRequireCoverage()
    {
        using TidyCommandTestContext invocation = new();
        var analysis = invocation.CreateResult(AnalysisCompletion.Complete, DependencyClassification.PossiblyUnused);
        Assert.Equal(RemovalCoverage.Unknown, analysis.Coverage);
        var result = await invocation.InvokeAsync((request, _, _) =>
        {
            Assert.Equal([new BuildContext("Production", "arm64"), new BuildContext("Debug", "Any CPU")], request.Contexts);
            return Task.FromResult(analysis with { Requests = request.Contexts! });
        }, false, "--check", "--context", "Production|arm64", "--context", "Debug|Any CPU", "--context", "Production|arm64");
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("Analysis incomplete", result.Output);
        Assert.DoesNotContain("Analysis complete", result.Output);
        Assert.Contains("Structural coverage: Incomplete", result.Output);
        Assert.Contains("Removal coverage: Incomplete", result.Output);
    }

    [Fact]
    public async Task CancellationDuringExplicitCheckTakesPrecedence()
    {
        using TidyCommandTestContext invocation = new();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var error = new StringWriter();
        var command = TidyCommand.Create(async (_, _, ct) =>
        {
            await cancellation.CancelAsync();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Cancellation did not reach analysis.");
        }, invocation.WorkingDirectory, false);

        int exit = await command.Parse(["--check", "--context", "Debug|AnyCPU"])
            .InvokeAsync(new InvocationConfiguration { Error = error }, cancellation.Token);

        Assert.Equal(130, exit);
        Assert.Contains("Analysis canceled.", error.ToString());
    }

    [Fact]
    public async Task InvokeAsync_WithCheckAndPossiblyUnused_ReturnsSuccessWithWarning()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(
            AnalysisCompletion.Complete,
            DependencyClassification.PossiblyUnused);

        CommandResult result = await invocation.InvokeAsync(analysis, "--check");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("! Possibly unused Example.Package 1.0.0", result.Output);
        Assert.Contains("not confirmed removable", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithCheckAndSafeToRemove_ReturnsCheckFailure()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(
            AnalysisCompletion.Complete,
            DependencyClassification.SafeToRemove);

        CommandResult result = await invocation.InvokeAsync(analysis, "--check");

        Assert.Equal(2, result.ExitCode);
    }

    [Fact]
    public async Task InvokeAsync_WithIncompleteAndSafeToRemove_PrefersIncompleteExitCode()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(
            AnalysisCompletion.Incomplete,
            DependencyClassification.SafeToRemove);

        CommandResult result = await invocation.InvokeAsync(analysis, "--check");

        Assert.Equal(3, result.ExitCode);
    }

    [Fact]
    public async Task InvokeAsync_WithCompleteUnknown_DoesNotTreatClassificationAsIncomplete()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(
            AnalysisCompletion.Complete,
            DependencyClassification.Unknown);

        CommandResult result = await invocation.InvokeAsync(analysis, "--check");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("? Unknown Example.Package 1.0.0", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithPartialSolution_PreservesSuccessfulProjectAndReturnsIncomplete()
    {
        using TidyCommandTestContext invocation = new();
        string successfulPath = Path.Combine(invocation.WorkingDirectory, "App.csproj");
        string missingPath = Path.Combine(invocation.WorkingDirectory, "Missing.csproj");
        var target = new ResolvedTarget(
            Path.Combine(invocation.WorkingDirectory, "App.slnx"),
            TargetType.Solution);
        ProjectAnalysisResult successful = CreateProjectResult(
            successfulPath,
            AnalysisCompletion.Complete,
            DependencyClassification.Used);
        var missing = new ProjectAnalysisResult(
            missingPath,
            IsSupported: true,
            AnalysisCompletion.Failed,
            Classification: null,
            Diagnostics:
            [
                new AnalysisDiagnostic(
                    "Analysis",
                    "DTA5003",
                    AnalysisDiagnosticSeverity.Error,
                    "The project file was not found.")
            ]);
        var analysis = new DependencyAnalysisResult(
            target,
            MSBuildInstance: null,
            AnalysisCompletion.Incomplete,
            [successful, missing],
            Diagnostics: []);

        CommandResult result = await invocation.InvokeAsync(analysis, "--verbose");

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("App.csproj", result.Output);
        Assert.Contains("Missing", result.Output);
        Assert.Contains("The project file was not found.", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithDiff_RejectsUnsupportedModeWithoutAnalysis()
    {
        using TidyCommandTestContext invocation = new();
        bool invoked = false;

        CommandResult result = await invocation.InvokeAsync(
            async (_, _, _) =>
            {
                invoked = true;
                await Task.Yield();
                throw new InvalidOperationException();
            },
            showProgress: false,
            "--diff");

        Assert.Equal(1, result.ExitCode);
        Assert.False(invoked);
        Assert.Contains("Dependency removal and diff generation are not yet supported", result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithTargetSelectionFailure_ReturnsUsageError()
    {
        using TidyCommandTestContext invocation = new();
        CommandResult result = await invocation.InvokeAsync(
            (_, _, _) => throw new TargetSelectionException("No project was found."),
            showProgress: false);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("No project was found.", result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithUnexpectedFailure_ReturnsFatalError()
    {
        using TidyCommandTestContext invocation = new();
        CommandResult result = await invocation.InvokeAsync(
            (_, _, _) => throw new InvalidOperationException("SDK failed."),
            showProgress: false);

        Assert.Equal(4, result.ExitCode);
        Assert.Contains("Analysis failed: SDK failed.", result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithRedirectedWriter_DoesNotPrintProgress()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(
            AnalysisCompletion.Complete);

        CommandResult result = await invocation.InvokeAsync(
            (_, progress, _) =>
            {
                Assert.Null(progress);
                return Task.FromResult(analysis);
            },
            showProgress: true);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithConflictingModes_ReturnsError()
    {
        using TidyCommandTestContext invocation = new();
        CommandResult result = await invocation.InvokeAsync(
            invocation.CreateResult(AnalysisCompletion.Complete),
            "--check",
            "--diff");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--check and --diff cannot be used together.", result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithConflictingTargets_ReturnsError()
    {
        using TidyCommandTestContext invocation = new();
        CommandResult result = await invocation.InvokeAsync(
            invocation.CreateResult(AnalysisCompletion.Complete),
            "--project",
            "App.csproj",
            "--solution",
            "App.slnx");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--project and --solution cannot be used together.", result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithUnknownOption_ReturnsError()
    {
        using TidyCommandTestContext invocation = new();
        CommandResult result = await invocation.InvokeAsync(
            invocation.CreateResult(AnalysisCompletion.Complete),
            "--unknown");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Unrecognized command or argument '--unknown'.", result.Error);
    }
}

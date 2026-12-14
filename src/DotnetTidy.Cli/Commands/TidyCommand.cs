using System.CommandLine;
using DotnetTidy.Cli.Execution;
using DotnetTidy.Cli.Options;
using DotnetTidy.Cli.Reporting;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Discovery;
using DotnetTidy.Core.Domain.Analysis;
using Spectre.Console;

namespace DotnetTidy.Cli.Commands;

public sealed class TidyCommand
{
    public static RootCommand Create()
    {
        return Create(
            DependencyAnalysisCoordinator.AnalyzeAsync,
            Environment.CurrentDirectory,
            Environment.UserInteractive &&
            !Console.IsOutputRedirected &&
            !Console.IsErrorRedirected &&
            Environment.GetEnvironmentVariable("CI") is null);
    }

    internal static RootCommand Create(
        AnalysisRunner analysisRunner,
        string workingDirectory,
        bool showProgress)
    {
        var checkOption = new Option<bool>("--check")
        {
            Description = "Check dependencies without modifying files."
        };

        var diffOption = new Option<bool>("--diff")
        {
            Description = "Unavailable in the analysis-only Alpha."
        };

        var projectOption = new Option<string?>("--project")
        {
            Description = "Path to the target project."
        };

        var solutionOption = new Option<string?>("--solution")
        {
            Description = "Path to the target solution."
        };

        var verboseOption = new Option<bool>("--verbose", "-v")
        {
            Description = "Enable detailed output."
        };

        var command = new RootCommand(
            "A safety-first dependency hygiene tool for .NET.")
        {
            checkOption,
            diffOption,
            projectOption,
            solutionOption,
            verboseOption
        };

        command.Validators.Add(result =>
        {
            if (result.GetValue(checkOption) &&
                result.GetValue(diffOption))
            {
                result.AddError(
                    "--check and --diff cannot be used together.");
            }

            if (result.GetValue(projectOption) is not null &&
                result.GetValue(solutionOption) is not null)
            {
                result.AddError(
                    "--project and --solution cannot be used together.");
            }
        });

        command.SetAction(async (parseResult, ct) =>
        {
            var options = new TidyOptions(
                parseResult.GetValue(checkOption),
                parseResult.GetValue(diffOption),
                parseResult.GetValue(projectOption),
                parseResult.GetValue(solutionOption),
                parseResult.GetValue(verboseOption));

            return await ExecuteAsync(
                options,
                parseResult.InvocationConfiguration.Output,
                parseResult.InvocationConfiguration.Error,
                workingDirectory,
                showProgress,
                analysisRunner,
                ct).ConfigureAwait(false);
        });

        return command;
    }

    private static async Task<int> ExecuteAsync(
        TidyOptions options,
        TextWriter output,
        TextWriter error,
        string workingDirectory,
        bool showProgress,
        AnalysisRunner analysisRunner,
        CancellationToken ct)
    {
        if (options.Mode == ExecutionMode.Diff)
        {
            error.WriteLine(
                "error: --diff is unavailable in the analysis-only Alpha. " +
                "Dependency removal and diff generation are not yet supported.");
            return ExitCodes.InvalidUsageOrTarget;
        }

        var request = new DependencyAnalysisRequest(
            workingDirectory,
            options.Project,
            options.Solution);
        try
        {
            IAnsiConsole console = AnalysisReporter.CreateConsole(output, showProgress);
            DependencyAnalysisResult result = await ProgressReporter.RunAsync(
                (progress, token) => analysisRunner(request, progress, token),
                console,
                ct).ConfigureAwait(false);

            AnalysisReporter.Write(
                result,
                console,
                workingDirectory,
                options.Verbose);

            return ExitCodeResolver.Resolve(options.Mode, result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error.WriteLine("Analysis canceled.");
            return ExitCodes.Canceled;
        }
        catch (TargetSelectionException exception)
        {
            error.WriteLine($"error: {exception.Message}");
            return ExitCodes.InvalidUsageOrTarget;
        }
        catch (Exception exception)
        {
            error.WriteLine($"error: Analysis failed: {exception.Message}");

            if (options.Verbose)
            {
                error.WriteLine(exception);
            }

            return ExitCodes.FatalError;
        }
    }
}

internal delegate Task<DependencyAnalysisResult> AnalysisRunner(
    DependencyAnalysisRequest request,
    Action<AnalysisProgress>? progress,
    CancellationToken ct);

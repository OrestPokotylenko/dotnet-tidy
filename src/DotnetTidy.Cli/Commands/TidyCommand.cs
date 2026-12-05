using System.CommandLine;
using DotnetTidy.Cli.Options;

namespace DotnetTidy.Cli.Commands;

public sealed class TidyCommand
{
    public static RootCommand Create()
    {
        var checkOption = new Option<bool>("--check")
        {
            Description = "Check dependencies without modifying files."
        };

        var diffOption = new Option<bool>("--diff")
        {
            Description = "Preview proposed dependency changes."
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

        command.SetAction(parseResult =>
        {
            var options = new TidyOptions(
                parseResult.GetValue(checkOption),
                parseResult.GetValue(diffOption),
                parseResult.GetValue(projectOption),
                parseResult.GetValue(solutionOption),
                parseResult.GetValue(verboseOption));

            WritePlaceholderOutput(
                options,
                parseResult.InvocationConfiguration.Output);

            return 0;
        });

        return command;
    }

    private static void WritePlaceholderOutput(
        TidyOptions options,
        TextWriter output)
    {
        string command = options.Check
            ? "check"
            : options.Diff
                ? "diff"
                : "tidy";

        output.WriteLine($"Running placeholder command: {command}");

        if (options.Project is not null)
        {
            output.WriteLine($"Target project: {options.Project}");
        }
        else if (options.Solution is not null)
        {
            output.WriteLine($"Target solution: {options.Solution}");
        }
        else
        {
            output.WriteLine("Target: current directory");
        }

        if (options.Verbose)
        {
            output.WriteLine("Verbose output enabled.");
        }
    }
}

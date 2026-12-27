using DotnetTidy.Cli.Execution;

namespace DotnetTidy.Cli.Options;

internal sealed record TidyOptions(
    bool Check,
    bool Diff,
    string? Project,
    string? Solution,
    bool Verbose,
    string[]? Contexts = null)
{
    public ExecutionMode Mode => Check
        ? ExecutionMode.Check
        : Diff
            ? ExecutionMode.Diff
            : ExecutionMode.Analyze;
}

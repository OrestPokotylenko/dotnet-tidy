namespace DotnetTidy.Cli.Options;

internal sealed record TidyOptions(
    bool Check,
    bool Diff,
    string? Project,
    string? Solution,
    bool Verbose);

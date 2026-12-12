namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record AssemblyUsage(
    string Identity,
    string Name,
    string? Version,
    string? Path,
    string? ReferencedProjectPath,
    bool? IsUsed);

namespace DotnetTidy.Core.Domain.Discovery;

internal sealed record ResolvedTarget(
    string Path,
    TargetType Type
);

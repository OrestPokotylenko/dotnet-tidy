namespace DotnetTidy.Core.Domain.Analysis;

internal enum RuntimeUsageKind
{
    PInvoke,
    NativeLibraryLoad,
    AssemblyLoad
}

internal sealed record RuntimeUsageEvidence(
    RuntimeUsageKind Kind,
    string? Name,
    string? SourcePath,
    string Detail);

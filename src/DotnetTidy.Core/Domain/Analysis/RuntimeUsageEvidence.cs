namespace DotnetTidy.Core.Domain.Analysis;

internal enum RuntimeUsageKind
{
    PInvoke,
    NativeLibraryLoad,
    AssemblyAwareNativeLibraryLoad,
    AssemblyLoad,
    AssemblyPath
}

internal sealed record RuntimeUsageEvidence(
    RuntimeUsageKind Kind,
    string? Name,
    string? SourcePath,
    string Detail,
    RuntimeAssetMatch? Match = null);

internal sealed record RuntimeAssetMatch(
    string Path,
    string AssetType,
    string? RuntimeIdentifier,
    bool IsCandidate);

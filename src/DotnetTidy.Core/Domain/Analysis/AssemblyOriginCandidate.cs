using DotnetTidy.Core.Domain.Dependencies;

namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record AssemblyOriginCandidate(
    AssemblyOriginKind Kind,
    string? DependencyId,
    string? DependencyVersion,
    DependencyType? DependencyType,
    string? AssetPath,
    string? ProjectPath);

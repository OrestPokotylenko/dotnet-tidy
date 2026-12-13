namespace DotnetTidy.Core.Domain.Classification;

internal sealed record DependencyClassificationEvidence(
    string Kind,
    string Value,
    string? Detail = null);

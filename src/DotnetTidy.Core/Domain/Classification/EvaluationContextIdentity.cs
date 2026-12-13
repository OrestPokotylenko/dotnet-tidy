namespace DotnetTidy.Core.Domain.Classification;

internal sealed record EvaluationContextIdentity(
    string TargetFramework,
    string Configuration,
    string Platform,
    string? RuntimeIdentifier);

namespace DotnetTidy.Core.Domain.Evaluation;

public sealed record CentralPackageVersion(
    string Id,
    string Version,
    string DefiningProjectPath);

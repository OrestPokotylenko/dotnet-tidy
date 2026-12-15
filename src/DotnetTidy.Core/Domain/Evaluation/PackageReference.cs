namespace DotnetTidy.Core.Domain.Evaluation;

internal record PackageReference(
    string Id,
    string? Version,
    string? VersionOverride,
    string? PrivateAssets,
    string? IncludeAssets,
    string? ExcludeAssets,
    string DefiningProjectPath,
    bool IsImplicitlyDefined,
    DependencyDeclarationLocation? DeclarationLocation = null);

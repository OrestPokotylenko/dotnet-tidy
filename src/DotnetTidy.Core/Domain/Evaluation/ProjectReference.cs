namespace DotnetTidy.Core.Domain.Evaluation;

internal record ProjectReference(
    string Path,
    string DefiningProjectPath,
    bool ReferenceOutputAssembly,
    string? IncludeAssets,
    string? ExcludeAssets,
    string? PrivateAssets,
    DependencyDeclarationLocation? DeclarationLocation = null,
    string? ContextMetadata = null);

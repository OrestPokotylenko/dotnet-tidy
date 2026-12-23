namespace DotnetTidy.Core.Domain.Evaluation;

internal sealed record ResolvedAssemblyReference(
    string Path,
    ResolvedAssemblyReferenceKind Kind,
    string? ProjectPath,
    string? OriginalItemSpec,
    string? FrameworkReferenceName = null,
    string? FrameworkReferenceVersion = null);

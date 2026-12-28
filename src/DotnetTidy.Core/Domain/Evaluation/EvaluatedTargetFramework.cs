namespace DotnetTidy.Core.Domain.Evaluation;

internal sealed record EvaluatedTargetFramework(
    string TargetFramework,
    string Configuration,
    string Platform,
    string? RuntimeIdentifier,
    string AssetsFilePath,
    bool ManagePackageVersionsCentrally,
    bool CentralPackageTransitivePinningEnabled,
    bool CentralPackageVersionOverrideEnabled,
    IReadOnlyList<PackageReference> PackageReferences,
    IReadOnlyList<ProjectReference> ProjectReferences,
    IReadOnlyList<AssemblyReference> AssemblyReferences,
    IReadOnlyList<CentralPackageVersion> CentralPackageVersions,
    IReadOnlyList<string>? ImportedFiles = null,
    string? TargetPath = null)
{
    public CompilationInputs? Inputs
    {
        get; init;
    }
}

internal sealed record CompilationInputs(
    IReadOnlyList<string> Sources,
    string IntermediateDirectory,
    string ExtensionsDirectory,
    IReadOnlyDictionary<string, string>? SolutionProperties);

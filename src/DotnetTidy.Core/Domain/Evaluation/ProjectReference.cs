namespace DotnetTidy.Core.Domain.Evaluation;

internal record ProjectReference(
    string Path,
    string DefiningProjectPath,
    bool ReferenceOutputAssembly);

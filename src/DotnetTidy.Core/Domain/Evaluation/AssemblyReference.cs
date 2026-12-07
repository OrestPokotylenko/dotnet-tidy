namespace DotnetTidy.Core.Domain.Evaluation;

internal record AssemblyReference(
    string Name,
    string? HintPath,
    string DefiningProjectPath);

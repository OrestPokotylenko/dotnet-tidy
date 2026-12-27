namespace DotnetTidy.Core.Domain.Classification;

internal sealed record EvaluationContextIdentity(
    string TargetFramework,
    string Configuration,
    string Platform,
    string? RuntimeIdentifier)
{
    // Scoped after the project-local analysis. Two solution selections can map to
    // the same pair while supplying different CurrentSolutionConfigurationContents.
    public Analysis.BuildContext? SolutionSelection
    {
        get; init;
    }
}

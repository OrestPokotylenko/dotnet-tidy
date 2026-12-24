using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;

namespace DotnetTidy.Cli.Reporting;

internal sealed record AnalysisSummary(
    int CompleteProjects,
    int IncompleteProjects,
    int FailedProjects,
    int Used,
    int SafeToRemove,
    int PossiblyUnused,
    int Unknown,
    int Ignored,
    int Excluded,
    int ActionableSafeToRemove,
    int VisiblePossiblyUnused)
{
    public static AnalysisSummary Create(DependencyAnalysisResult result)
    {
        DependencyDeclarationClassification[] declarations = [.. result.Projects
            .Where(project => project.Classification is not null)
            .SelectMany(project => project.Classification!.Declarations)];

        return new AnalysisSummary(
            result.Projects.Count(project =>
                project.Completion == AnalysisCompletion.Complete),
            result.Projects.Count(project =>
                project.Completion == AnalysisCompletion.Incomplete),
            result.Projects.Count(project =>
                project.Completion == AnalysisCompletion.Failed),
            Count(declarations, DependencyClassification.Used),
            Count(declarations, DependencyClassification.SafeToRemove),
            Count(declarations, DependencyClassification.PossiblyUnused),
            Count(declarations, DependencyClassification.Unknown),
            Count(declarations, DependencyClassification.Ignored),
            declarations.Count(item => result.Exclusions.Match(item)?.IsExclusion == true),
            declarations.Count(item => item.Classification == DependencyClassification.SafeToRemove &&
                result.Exclusions.AllowsConsideration(item)),
            declarations.Count(item => item.Classification == DependencyClassification.PossiblyUnused &&
                result.Exclusions.AllowsConsideration(item)));
    }

    private static int Count(
        IEnumerable<DependencyDeclarationClassification> declarations,
        DependencyClassification classification)
    {
        return declarations.Count(declaration =>
            declaration.Classification == classification);
    }
}

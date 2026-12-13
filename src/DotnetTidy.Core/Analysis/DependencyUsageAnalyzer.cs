using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.IO;

namespace DotnetTidy.Core.Analysis;

internal static class DependencyUsageAnalyzer
{
    public static ProjectDependencyUsageAnalysis Analyze(
        EvaluatedProject project,
        IReadOnlyList<DependencyGraph> graphs,
        ProjectUsageAnalysis assemblyUsage,
        IReadOnlyList<ReferenceResolutionAnalysis> resolvedReferences,
        CancellationToken ct = default)
    {
        List<FrameworkDependencyUsageAnalysis> frameworks = [];

        foreach (EvaluatedTargetFramework evaluation in project.TargetFrameworks)
        {
            ct.ThrowIfCancellationRequested();

            DependencyGraph[] matchingGraphs = [.. graphs.Where(graph =>
                MatchesGraphContext(evaluation, graph))];
            FrameworkUsageAnalysis[] matchingUsage = [.. assemblyUsage.Frameworks
                .Where(usage => MatchesAnalysisContext(evaluation, usage))];

            if (matchingGraphs.Length != 1)
            {
                frameworks.Add(CreateUnavailableContext(
                    evaluation,
                    matchingGraphs.Length == 0
                        ? "No restored dependency graph matches the required evaluation context."
                        : "Multiple restored dependency graphs match the required evaluation context."));
                continue;
            }

            FrameworkUsageAnalysis usage = matchingUsage.Length switch
            {
                1 => matchingUsage[0],
                0 => CreateMissingUsage(evaluation),
                _ => CreateAmbiguousUsage(evaluation)
            };

            ReferenceResolutionAnalysis[] matchingReferences = [..
                resolvedReferences.Where(references =>
                    MatchesReferenceContext(evaluation, references))];
            ReferenceResolutionAnalysis references = matchingReferences.Length switch
            {
                1 => matchingReferences[0],
                0 => CreateMissingReferences(evaluation),
                _ => CreateAmbiguousReferences(evaluation)
            };

            FrameworkAssemblyMappingAnalysis mappings =
                AssemblyDependencyMapper.Map(
                    evaluation,
                    matchingGraphs[0],
                    usage,
                    references,
                    ct);

            frameworks.Add(DependencyUsageAggregator.Aggregate(
                evaluation,
                matchingGraphs[0],
                usage,
                mappings,
                ct));
        }

        return new ProjectDependencyUsageAnalysis(
            project.Path,
            [.. frameworks
                .OrderBy(framework => framework.TargetFramework, StringComparer.Ordinal)
                .ThenBy(framework => framework.Configuration, StringComparer.Ordinal)
                .ThenBy(framework => framework.Platform, StringComparer.Ordinal)
                .ThenBy(framework => framework.RuntimeIdentifier, StringComparer.Ordinal)]);
    }

    private static bool MatchesGraphContext(
        EvaluatedTargetFramework evaluation,
        DependencyGraph graph)
    {
        return string.Equals(
                   evaluation.TargetFramework,
                   graph.TargetFramework,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.RuntimeIdentifier,
                   graph.RuntimeIdentifier,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesAnalysisContext(
        EvaluatedTargetFramework evaluation,
        FrameworkUsageAnalysis usage)
    {
        return string.Equals(
                   evaluation.TargetFramework,
                   usage.TargetFramework,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.Configuration,
                   usage.Configuration,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.Platform,
                   usage.Platform,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.RuntimeIdentifier,
                   usage.RuntimeIdentifier,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesReferenceContext(
        EvaluatedTargetFramework evaluation,
        ReferenceResolutionAnalysis references)
    {
        return string.Equals(
                   evaluation.TargetFramework,
                   references.TargetFramework,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.Configuration,
                   references.Configuration,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.Platform,
                   references.Platform,
                   StringComparison.OrdinalIgnoreCase) &&
               string.Equals(
                   evaluation.RuntimeIdentifier,
                   references.RuntimeIdentifier,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static FrameworkUsageAnalysis CreateMissingUsage(
        EvaluatedTargetFramework evaluation)
    {
        return CreateUnavailableUsage(
            evaluation,
            "Roslyn analysis is missing for the required evaluation context.");
    }

    private static FrameworkUsageAnalysis CreateAmbiguousUsage(
        EvaluatedTargetFramework evaluation)
    {
        return CreateUnavailableUsage(
            evaluation,
            "Multiple Roslyn analyses match the required evaluation context.");
    }

    private static FrameworkUsageAnalysis CreateUnavailableUsage(
        EvaluatedTargetFramework evaluation,
        string message)
    {
        return new FrameworkUsageAnalysis(
            evaluation.TargetFramework,
            evaluation.Configuration,
            evaluation.Platform,
            evaluation.RuntimeIdentifier,
            AnalysisStatus.Incomplete,
            Assemblies: [],
            Diagnostics:
            [
                new AnalysisDiagnostic(
                    "DependencyUsage",
                    "DTU3001",
                    AnalysisDiagnosticSeverity.Error,
                    message)
            ]);
    }

    private static ReferenceResolutionAnalysis CreateMissingReferences(
        EvaluatedTargetFramework evaluation)
    {
        return CreateUnavailableReferences(
            evaluation,
            "Resolved assembly reference information is missing for the required evaluation context.");
    }

    private static ReferenceResolutionAnalysis CreateAmbiguousReferences(
        EvaluatedTargetFramework evaluation)
    {
        return CreateUnavailableReferences(
            evaluation,
            "Multiple resolved assembly reference results match the required evaluation context.");
    }

    private static ReferenceResolutionAnalysis CreateUnavailableReferences(
        EvaluatedTargetFramework evaluation,
        string message)
    {
        return new ReferenceResolutionAnalysis(
            evaluation.TargetFramework,
            evaluation.Configuration,
            evaluation.Platform,
            evaluation.RuntimeIdentifier,
            AnalysisStatus.Incomplete,
            References: [],
            Diagnostics:
            [
                new AnalysisDiagnostic(
                    "ReferenceResolution",
                    "DTU3002",
                    AnalysisDiagnosticSeverity.Error,
                    message)
            ]);
    }

    private static FrameworkDependencyUsageAnalysis CreateUnavailableContext(
        EvaluatedTargetFramework evaluation,
        string message)
    {
        List<DependencyUsage> dependencies = [];

        foreach (Domain.Evaluation.PackageReference reference in evaluation.PackageReferences)
        {
            dependencies.Add(new DependencyUsage(
                reference.Id,
                reference.VersionOverride ?? reference.Version,
                DependencyType.Package,
                IsDirectDependency: true,
                IsDeclarationOnly: true,
                DependencyUsageStatus.Unknown,
                Assets: null,
                ProjectReference: null,
                Assemblies: [],
                Diagnostics:
                [
                    new AnalysisDiagnostic(
                        "DependencyUsage",
                        "DTU3003",
                        AnalysisDiagnosticSeverity.Error,
                        message)
                ]));
        }

        foreach (ProjectReference reference in evaluation.ProjectReferences)
        {
            bool notApplicable = !reference.ReferenceOutputAssembly;
            dependencies.Add(new DependencyUsage(
                PathUtilities.Normalize(reference.Path),
                Version: null,
                DependencyType.Project,
                IsDirectDependency: true,
                IsDeclarationOnly: true,
                notApplicable
                    ? DependencyUsageStatus.NotApplicable
                    : DependencyUsageStatus.Unknown,
                Assets: null,
                reference,
                Assemblies: [],
                Diagnostics:
                [
                    new AnalysisDiagnostic(
                        "DependencyUsage",
                        notApplicable ? "DTU2010" : "DTU3003",
                        notApplicable
                            ? AnalysisDiagnosticSeverity.Info
                            : AnalysisDiagnosticSeverity.Error,
                        notApplicable
                            ? "The project reference has ReferenceOutputAssembly=false. This is not a removal-safety conclusion."
                            : message)
                ]));
        }

        return new FrameworkDependencyUsageAnalysis(
            evaluation.TargetFramework,
            evaluation.Configuration,
            evaluation.Platform,
            evaluation.RuntimeIdentifier,
            AnalysisStatus.Incomplete,
            dependencies,
            AssemblyMappings: [],
            Diagnostics:
            [
                new AnalysisDiagnostic(
                    "DependencyUsage",
                    "DTU3004",
                    AnalysisDiagnosticSeverity.Error,
                    message)
            ]);
    }
}

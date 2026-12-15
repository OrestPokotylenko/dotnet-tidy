using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.IO;

namespace DotnetTidy.Core.Analysis;

internal static class AssemblyDependencyMapper
{
    public static FrameworkAssemblyMappingAnalysis Map(
        EvaluatedTargetFramework evaluation,
        DependencyGraph graph,
        FrameworkUsageAnalysis assemblyUsage,
        ReferenceResolutionAnalysis resolvedReferences,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var pathCandidates = new Dictionary<
            string,
            List<AssemblyOriginCandidate>>(PathUtilities.Comparer);
        var projectCandidates = new Dictionary<
            string,
            List<AssemblyOriginCandidate>>(PathUtilities.Comparer);
        List<AnalysisDiagnostic> diagnostics = [];

        foreach (DependencyNode dependency in graph.Nodes.Values)
        {
            ct.ThrowIfCancellationRequested();

            if (dependency.Type == DependencyType.Package)
            {
                AddPackageCandidates(
                    dependency,
                    graph.PackageFolders,
                    pathCandidates,
                    diagnostics);
            }
            else if (dependency.Type == DependencyType.Project &&
                     dependency.ProjectPath is not null)
            {
                var candidate = new AssemblyOriginCandidate(
                    AssemblyOriginKind.Project,
                    dependency.Id,
                    dependency.Version,
                    dependency.Type,
                    AssetPath: null,
                    dependency.ProjectPath);

                AddCandidate(
                    projectCandidates,
                    dependency.ProjectPath,
                    candidate);
            }
        }

        var resolvedByPath = resolvedReferences.References
            .GroupBy(reference => reference.Path, PathUtilities.Comparer)
            .ToDictionary(
                group => group.Key,
                group => group.ToArray(),
                PathUtilities.Comparer);

        var mappings = new AssemblyDependencyMapping[
            assemblyUsage.Assemblies.Count];

        for (int i = 0; i < assemblyUsage.Assemblies.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            AssemblyUsage assembly = assemblyUsage.Assemblies[i];
            List<AssemblyOriginCandidate> candidates = [];

            if (assembly.Path is not null)
            {
                string path = PathUtilities.Normalize(assembly.Path);

                if (pathCandidates.TryGetValue(path, out var packageCandidates))
                {
                    candidates.AddRange(packageCandidates);
                }

                if (resolvedByPath.TryGetValue(path, out var references))
                {
                    foreach (ResolvedAssemblyReference reference in references)
                    {
                        AddResolvedCandidate(
                            reference,
                            path,
                            projectCandidates,
                            candidates);
                    }
                }
            }

            if (assembly.ReferencedProjectPath is not null)
            {
                string projectPath = PathUtilities.Normalize(
                    assembly.ReferencedProjectPath);

                if (projectCandidates.TryGetValue(
                        projectPath,
                        out var referencedProjects))
                {
                    candidates.AddRange(referencedProjects);
                }
            }

            AssemblyOriginCandidate[] orderedCandidates = [.. candidates
                .Distinct()
                .OrderBy(candidate => candidate.Kind)
                .ThenBy(candidate => candidate.DependencyId, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.AssetPath, StringComparer.Ordinal)
                .ThenBy(candidate => candidate.ProjectPath, StringComparer.Ordinal)];

            AssemblyMappingStatus status = orderedCandidates.Length switch
            {
                0 => AssemblyMappingStatus.Unresolved,
                1 => AssemblyMappingStatus.Mapped,
                _ => AssemblyMappingStatus.Ambiguous
            };

            AnalysisDiagnostic[] mappingDiagnostics = status switch
            {
                AssemblyMappingStatus.Unresolved =>
                [
                    new AnalysisDiagnostic(
                        "AssemblyMapping",
                        "DTU1001",
                        AnalysisDiagnosticSeverity.Warning,
                        $"Assembly '{assembly.Identity}' could not be associated with a reliable origin.")
                ],
                AssemblyMappingStatus.Ambiguous =>
                [
                    new AnalysisDiagnostic(
                        "AssemblyMapping",
                        "DTU1002",
                        AnalysisDiagnosticSeverity.Warning,
                        $"Assembly '{assembly.Identity}' has multiple possible origins.")
                ],
                _ => []
            };

            mappings[i] = new AssemblyDependencyMapping(
                assembly,
                status,
                orderedCandidates,
                mappingDiagnostics);
        }

        return new FrameworkAssemblyMappingAnalysis(
            evaluation.TargetFramework,
            evaluation.Configuration,
            evaluation.Platform,
            evaluation.RuntimeIdentifier,
            resolvedReferences.Status,
            [.. mappings
                .OrderBy(mapping => mapping.Assembly.Identity, StringComparer.Ordinal)
                .ThenBy(mapping => mapping.Assembly.Path, StringComparer.Ordinal)],
            OrderDiagnostics([
                .. diagnostics,
                .. resolvedReferences.Diagnostics
            ]));
    }

    private static void AddPackageCandidates(
        DependencyNode dependency,
        IReadOnlyList<string> packageFolders,
        Dictionary<string, List<AssemblyOriginCandidate>> candidates,
        List<AnalysisDiagnostic> diagnostics)
    {
        if (dependency.PackagePath is null)
        {
            diagnostics.Add(new AnalysisDiagnostic(
                "AssemblyMapping",
                "DTU1003",
                AnalysisDiagnosticSeverity.Error,
                $"Resolved installation path is missing for package '{dependency.Id}' version '{dependency.Version}'."));
            return;
        }

        if (packageFolders.Count == 0)
        {
            diagnostics.Add(new AnalysisDiagnostic(
                "AssemblyMapping",
                "DTU1004",
                AnalysisDiagnosticSeverity.Error,
                $"No package folders were restored for package '{dependency.Id}' version '{dependency.Version}'."));
            return;
        }

        foreach (string asset in dependency.Assets.Compile)
        {
            foreach (string packageFolder in packageFolders)
            {
                string assetPath = PathUtilities.Normalize(
                    Path.Combine(dependency.PackagePath, asset),
                    packageFolder);
                var candidate = new AssemblyOriginCandidate(
                    AssemblyOriginKind.Package,
                    dependency.Id,
                    dependency.Version,
                    dependency.Type,
                    assetPath,
                    ProjectPath: null);

                AddCandidate(candidates, assetPath, candidate);
            }
        }
    }

    private static void AddResolvedCandidate(
        ResolvedAssemblyReference reference,
        string path,
        Dictionary<string, List<AssemblyOriginCandidate>> projectCandidates,
        List<AssemblyOriginCandidate> candidates)
    {
        if (reference.Kind == ResolvedAssemblyReferenceKind.Project &&
            reference.ProjectPath is not null)
        {
            string projectPath = PathUtilities.Normalize(reference.ProjectPath);

            if (projectCandidates.TryGetValue(projectPath, out var projects))
            {
                candidates.AddRange(projects.Select(project =>
                    project with
                    {
                        AssetPath = path
                    }));
            }

            return;
        }

        AssemblyOriginKind? kind = reference.Kind switch
        {
            ResolvedAssemblyReferenceKind.Framework =>
                AssemblyOriginKind.Framework,
            ResolvedAssemblyReferenceKind.Explicit =>
                AssemblyOriginKind.ExplicitReference,
            _ => null
        };

        if (kind is not null)
        {
            candidates.Add(new AssemblyOriginCandidate(
                kind.Value,
                DependencyId: null,
                DependencyVersion: null,
                DependencyType: null,
                path,
                ProjectPath: null));
        }
    }

    private static void AddCandidate(
        Dictionary<string, List<AssemblyOriginCandidate>> candidates,
        string path,
        AssemblyOriginCandidate candidate)
    {
        if (!candidates.TryGetValue(path, out var pathCandidates))
        {
            pathCandidates = [];
            candidates.Add(path, pathCandidates);
        }

        pathCandidates.Add(candidate);
    }

    private static AnalysisDiagnostic[] OrderDiagnostics(
        IEnumerable<AnalysisDiagnostic> diagnostics)
    {
        return [.. diagnostics
            .Distinct()
            .OrderBy(diagnostic => diagnostic.Severity)
            .ThenBy(diagnostic => diagnostic.Source, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Id, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Message, StringComparer.Ordinal)];
    }
}

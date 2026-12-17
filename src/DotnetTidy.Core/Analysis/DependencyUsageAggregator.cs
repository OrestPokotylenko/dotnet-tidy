using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.IO;

namespace DotnetTidy.Core.Analysis;

internal static class DependencyUsageAggregator
{
    public static FrameworkDependencyUsageAnalysis Aggregate(
        EvaluatedTargetFramework evaluation,
        DependencyGraph graph,
        FrameworkUsageAnalysis assemblyUsage,
        FrameworkAssemblyMappingAnalysis mappings,
        CancellationToken ct = default)
    {
        List<DependencyUsage> dependencies = [];

        foreach (DependencyNode dependency in graph.Nodes.Values
                     .OrderBy(node => node.Id, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            dependencies.Add(AggregateDependency(
                dependency,
                graph.PackageFolders,
                assemblyUsage.Status,
                mappings.Assemblies,
                evaluation.ImportedFiles ?? [],
                assemblyUsage.AnalyzerReferences ?? []));
        }

        AddDeclarationOnlyProjectReferences(
            evaluation,
            graph,
            dependencies);

        return new FrameworkDependencyUsageAnalysis(
            evaluation.TargetFramework,
            evaluation.Configuration,
            evaluation.Platform,
            evaluation.RuntimeIdentifier,
            CombineStatus(assemblyUsage.Status, mappings.Status),
            [.. dependencies
                .OrderBy(dependency => dependency.Type)
                .ThenBy(dependency => dependency.Id, StringComparer.Ordinal)],
            mappings.Assemblies,
            OrderDiagnostics([
                .. assemblyUsage.Diagnostics,
                .. mappings.Diagnostics
            ]));
    }

    private static AnalysisStatus CombineStatus(
        AnalysisStatus assemblyUsageStatus,
        AnalysisStatus mappingStatus)
    {
        if (assemblyUsageStatus == AnalysisStatus.Failed ||
            mappingStatus == AnalysisStatus.Failed)
        {
            return AnalysisStatus.Failed;
        }

        return assemblyUsageStatus == AnalysisStatus.Success &&
               mappingStatus == AnalysisStatus.Success
            ? AnalysisStatus.Success
            : AnalysisStatus.Incomplete;
    }

    private static DependencyUsage AggregateDependency(
        DependencyNode dependency,
        IReadOnlyList<string> packageFolders,
        AnalysisStatus analysisStatus,
        IReadOnlyList<AssemblyDependencyMapping> mappings,
        IReadOnlyList<string> importedFiles,
        IReadOnlyList<string> analyzerReferences)
    {
        AssemblyDependencyMapping[] associatedMappings = [.. mappings.Where(
            mapping => mapping.Candidates.Any(candidate =>
                candidate.DependencyId is not null &&
                string.Equals(
                    candidate.DependencyId,
                    dependency.Id,
                    StringComparison.OrdinalIgnoreCase)))];

        if (analysisStatus != AnalysisStatus.Success)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.Unknown,
                associatedMappings,
                "DTU2001",
                "Roslyn analysis was not complete and authoritative.",
                GetParticipationEvidence(
                    dependency,
                    packageFolders,
                    importedFiles,
                    analyzerReferences));
        }

        DependencyParticipationEvidence[] participationEvidence =
            GetParticipationEvidence(
                dependency,
                packageFolders,
                importedFiles,
                analyzerReferences);

        if (participationEvidence.Length > 0)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.Used,
                associatedMappings,
                "DTU2011",
                "The dependency participates in the evaluated build or compilation outside ordinary source assembly usage.",
                participationEvidence);
        }

        bool hasReliableUsedAssembly = associatedMappings.Any(mapping =>
            mapping.Status == AssemblyMappingStatus.Mapped &&
            mapping.Assembly.IsUsed == true);

        if (hasReliableUsedAssembly)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.Used,
                associatedMappings,
                "DTU2002",
                "At least one reliably associated assembly is used.");
        }

        if (!dependency.Assets.HasLibraryInventory)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.Unknown,
                associatedMappings,
                "DTU2003",
                "The restored library inventory is incomplete.");
        }

        if (dependency.Assets.Compile.Count == 0)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.NotApplicable,
                associatedMappings,
                "DTU2004",
                "The dependency provides no relevant compile-time assemblies.");
        }

        if (associatedMappings.Any(mapping =>
                mapping.Status != AssemblyMappingStatus.Mapped ||
                mapping.Assembly.IsUsed is null))
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.Unknown,
                associatedMappings,
                "DTU2005",
                "Assembly ownership or usage evidence is incomplete or ambiguous.");
        }

        string[] unaccountedPackageAssets = dependency.Type ==
            DependencyType.Package
            ? GetUnaccountedPackageAssets(
                dependency,
                packageFolders,
                associatedMappings)
            : [];

        if (unaccountedPackageAssets.Length > 0)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.Unknown,
                associatedMappings,
                "DTU2006",
                $"Package '{dependency.Id}' version '{dependency.Version}' has expected compile assets that are missing or were not observed by Roslyn: {string.Join(", ", unaccountedPackageAssets.Select(asset => $"'{asset}'"))}. Verify the package installation and run 'dotnet restore'.");
        }

        if (dependency.Type == DependencyType.Project &&
            associatedMappings.Length == 0)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.Unknown,
                associatedMappings,
                "DTU2007",
                "The project dependency did not have a reliably associated compilation reference.");
        }

        if (dependency.Type == DependencyType.Unknown)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.Unknown,
                associatedMappings,
                "DTU2008",
                "The dependency type is unsupported for compile-time usage aggregation.");
        }

        return CreateUsage(
            dependency,
            DependencyUsageStatus.NotUsed,
            associatedMappings,
            "DTU2009",
            "All relevant compile-time assemblies are accounted for and none are used.");
    }

    private static string[] GetUnaccountedPackageAssets(
        DependencyNode dependency,
        IReadOnlyList<string> packageFolders,
        IReadOnlyList<AssemblyDependencyMapping> mappings)
    {
        if (dependency.PackagePath is null || packageFolders.Count == 0)
        {
            return [.. dependency.Assets.Compile];
        }

        var mappedPaths = mappings
            .Where(mapping => mapping.Status == AssemblyMappingStatus.Mapped)
            .SelectMany(mapping => mapping.Candidates)
            .Where(candidate => candidate.AssetPath is not null)
            .Select(candidate => candidate.AssetPath!)
            .ToHashSet(PathUtilities.Comparer);

        List<string> unaccountedAssets = [];

        foreach (string asset in dependency.Assets.Compile)
        {
            bool accountedFor = false;

            foreach (string packageFolder in packageFolders)
            {
                string assetPath = PathUtilities.Normalize(
                    Path.Combine(dependency.PackagePath, asset),
                    packageFolder);

                if (File.Exists(assetPath) && mappedPaths.Contains(assetPath))
                {
                    accountedFor = true;
                    break;
                }
            }

            if (!accountedFor)
            {
                unaccountedAssets.Add(asset);
            }
        }

        return [.. unaccountedAssets];
    }

    private static void AddDeclarationOnlyProjectReferences(
        EvaluatedTargetFramework evaluation,
        DependencyGraph graph,
        List<DependencyUsage> dependencies)
    {
        var resolvedProjects = graph.Nodes.Values
            .Where(node => node.Type == DependencyType.Project &&
                           node.ProjectPath is not null)
            .Select(node => node.ProjectPath!)
            .ToHashSet(PathUtilities.Comparer);

        foreach (ProjectReference reference in evaluation.ProjectReferences.Where(
                     reference => !reference.ReferenceOutputAssembly))
        {
            string projectPath = PathUtilities.Normalize(reference.Path);

            if (resolvedProjects.Contains(projectPath))
            {
                continue;
            }

            dependencies.Add(new DependencyUsage(
                Id: projectPath,
                Version: null,
                Type: DependencyType.Project,
                IsDirectDependency: true,
                IsDeclarationOnly: true,
                Status: DependencyUsageStatus.NotApplicable,
                Assets: null,
                ProjectReference: reference,
                Assemblies: [],
                Diagnostics:
                [
                    new AnalysisDiagnostic(
                        "DependencyUsage",
                        "DTU2010",
                        AnalysisDiagnosticSeverity.Info,
                        $"Project reference '{projectPath}' has ReferenceOutputAssembly=false and does not contribute a compilation assembly. This is not a removal-safety conclusion.")
                ]));
        }
    }

    private static DependencyUsage CreateUsage(
        DependencyNode dependency,
        DependencyUsageStatus status,
        IReadOnlyList<AssemblyDependencyMapping> mappings,
        string diagnosticId,
        string message,
        IReadOnlyList<DependencyParticipationEvidence>? participationEvidence = null)
    {
        return new DependencyUsage(
            dependency.Id,
            dependency.Version,
            dependency.Type,
            dependency.IsDirectDependency,
            IsDeclarationOnly: false,
            status,
            dependency.Assets,
            ProjectReference: null,
            mappings,
            [
                new AnalysisDiagnostic(
                    "DependencyUsage",
                    diagnosticId,
                    status == DependencyUsageStatus.Unknown
                        ? AnalysisDiagnosticSeverity.Warning
                        : AnalysisDiagnosticSeverity.Info,
                    message)
            ],
            participationEvidence ?? []);
    }

    private static DependencyParticipationEvidence[] GetParticipationEvidence(
        DependencyNode dependency,
        IReadOnlyList<string> packageFolders,
        IReadOnlyList<string> importedFiles,
        IReadOnlyList<string> analyzerReferences)
    {
        if (dependency.Type != DependencyType.Package ||
            dependency.PackagePath is null ||
            packageFolders.Count == 0)
        {
            return [];
        }

        Dictionary<string, (DependencyParticipationKind Kind, string Asset)> paths =
            new(PathUtilities.Comparer);

        foreach (string packageFolder in packageFolders)
        {
            foreach (string asset in dependency.Assets.Build
                         .Concat(dependency.Assets.BuildTransitive)
                         .Concat(dependency.Assets.BuildMultiTargeting))
            {
                paths[PathUtilities.Normalize(
                    Path.Combine(dependency.PackagePath, asset),
                    packageFolder)] = (
                    DependencyParticipationKind.MsBuildImport,
                    asset);
            }

            foreach (string asset in dependency.Assets.Analyzers)
            {
                paths[PathUtilities.Normalize(
                    Path.Combine(dependency.PackagePath, asset),
                    packageFolder)] = (
                    DependencyParticipationKind.AnalyzerReference,
                    asset);
            }
        }

        List<DependencyParticipationEvidence> evidence = [];

        foreach (string importedFile in importedFiles)
        {
            string normalized = PathUtilities.Normalize(importedFile);
            if (paths.TryGetValue(normalized, out var asset) &&
                asset.Kind == DependencyParticipationKind.MsBuildImport)
            {
                evidence.Add(new DependencyParticipationEvidence(
                    asset.Kind,
                    asset.Asset,
                    "The package asset was imported during MSBuild evaluation."));
            }
        }

        foreach (string analyzerReference in analyzerReferences)
        {
            string normalized = PathUtilities.Normalize(analyzerReference);
            if (paths.TryGetValue(normalized, out var asset) &&
                asset.Kind == DependencyParticipationKind.AnalyzerReference)
            {
                evidence.Add(new DependencyParticipationEvidence(
                    asset.Kind,
                    asset.Asset,
                    "The package analyzer or source generator was loaded by Roslyn."));
            }
        }

        return [.. evidence
            .Distinct()
            .OrderBy(item => item.Kind)
            .ThenBy(item => item.AssetPath, StringComparer.Ordinal)
            .ThenBy(item => item.Detail, StringComparer.Ordinal)];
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

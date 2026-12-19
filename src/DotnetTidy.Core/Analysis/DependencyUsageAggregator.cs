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
                assemblyUsage.AnalyzerReferences ?? [],
                assemblyUsage.RuntimeUsage ?? [],
                graph.Nodes.Values));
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
        IReadOnlyList<string> analyzerReferences,
        IReadOnlyList<RuntimeUsageEvidence> runtimeUsage,
        IEnumerable<DependencyNode> allDependencies)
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
                    analyzerReferences),
                []);
        }

        DependencyParticipationEvidence[] participationEvidence =
            GetParticipationEvidence(
                dependency,
                packageFolders,
                importedFiles,
                analyzerReferences);

        RuntimeUsageEvidence[] runtimeEvidence = GetRuntimeUsageEvidence(
            dependency,
            runtimeUsage,
            allDependencies);

        if (runtimeEvidence.Length > 0)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.NotUsed,
                associatedMappings,
                "DTU2012",
                "A literal runtime or native load name matched an applicable dependency asset, but static analysis cannot prove that the runtime will resolve or require this package asset.",
                participationEvidence,
                runtimeEvidence);
        }

        if (participationEvidence.Length > 0)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.Used,
                associatedMappings,
                "DTU2011",
                "The dependency participates in the evaluated build or compilation outside ordinary source assembly usage.",
                participationEvidence,
                []);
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

        if (dependency.Type == DependencyType.Package &&
            GetCompileAssetProblem(dependency, packageFolders, associatedMappings) is string problem)
        {
            return CreateUsage(
                dependency,
                DependencyUsageStatus.Unknown,
                associatedMappings,
                "DTU2006",
                $"Package '{dependency.Id}' version '{dependency.Version}'. {problem}");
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

    private static string? GetCompileAssetProblem(
        DependencyNode dependency,
        IReadOnlyList<string> packageFolders,
        IReadOnlyList<AssemblyDependencyMapping> mappings)
    {
        if (dependency.PackagePath is null || packageFolders.Count == 0)
        {
            string missingInfo = dependency.PackagePath is null
                ? "the package installation path"
                : "the package folders";
            return $"Cannot verify compile assets because restore metadata lacks {missingInfo}. " +
                $"Expected assets: {FormatAssets(dependency.Assets.Compile)}. " +
                "Run 'dotnet restore' and verify the package paths in project.assets.json.";
        }

        var mappedPaths = mappings
            .Where(mapping => mapping.Status == AssemblyMappingStatus.Mapped)
            .SelectMany(mapping => mapping.Candidates)
            .Where(candidate => candidate.AssetPath is not null)
            .Select(candidate => candidate.AssetPath!)
            .ToHashSet(PathUtilities.Comparer);

        List<string> missing = [];
        List<string> unobserved = [];

        foreach (string asset in dependency.Assets.Compile)
        {
            bool installed = false;
            bool accountedFor = false;

            foreach (string packageFolder in packageFolders)
            {
                string assetPath = PathUtilities.Normalize(
                    Path.Combine(dependency.PackagePath, asset),
                    packageFolder);

                if (!File.Exists(assetPath))
                {
                    continue;
                }

                installed = true;
                if (mappedPaths.Contains(assetPath))
                {
                    accountedFor = true;
                    break;
                }
            }

            if (!accountedFor)
            {
                (installed ? unobserved : missing).Add(asset);
            }
        }

        if (missing.Count == 0 && unobserved.Count == 0)
        {
            return null;
        }

        List<string> problems = [];
        if (missing.Count > 0)
        {
            problems.Add($"Compile assets not found in any configured package folder: {FormatAssets(missing)}. " +
                "Verify the package installation and run 'dotnet restore' with a fresh package folder.");
        }

        if (unobserved.Count > 0)
        {
            problems.Add($"Installed compile assets without a matching Roslyn reference: {FormatAssets(unobserved)}. " +
                "Check MSBuild reference resolution and conflict diagnostics for this target framework.");
        }

        return string.Join(" ", problems);

        static string FormatAssets(IEnumerable<string> assets) =>
            string.Join(", ", assets.Order(StringComparer.Ordinal).Select(asset => $"'{asset}'"));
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
        IReadOnlyList<DependencyParticipationEvidence>? participationEvidence = null,
        IReadOnlyList<RuntimeUsageEvidence>? runtimeUsage = null)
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
            participationEvidence ?? [],
            runtimeUsage ?? []);
    }

    private static RuntimeUsageEvidence[] GetRuntimeUsageEvidence(
        DependencyNode dependency,
        IReadOnlyList<RuntimeUsageEvidence> runtimeUsage,
        IEnumerable<DependencyNode> allDependencies)
    {
        if (dependency.Type != DependencyType.Package || runtimeUsage.Count == 0)
        {
            return [];
        }

        return [.. runtimeUsage
            .Where(item => item.Name is not null)
            .Select(item => (Evidence: item, Owners: FindOwners(item, allDependencies)))
            .Where(item => item.Owners.Count == 1 &&
                string.Equals(item.Owners[0], dependency.Id, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Evidence)];
    }

    private static List<string> FindOwners(
        RuntimeUsageEvidence evidence,
        IEnumerable<DependencyNode> dependencies)
    {
        return [.. dependencies
            .Where(node => node.Type == DependencyType.Package &&
                GetAssetNames(node, evidence.Kind).Any(name =>
                    string.Equals(name, Path.GetFileNameWithoutExtension(evidence.Name), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, evidence.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(node => node.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static IEnumerable<string> GetAssetNames(
        DependencyNode dependency,
        RuntimeUsageKind kind)
    {
        IEnumerable<string> assets = kind is RuntimeUsageKind.PInvoke or RuntimeUsageKind.NativeLibraryLoad
            ? dependency.Assets.Native.Concat(dependency.Assets.NativeRuntimeTargets ?? [])
            : dependency.Assets.Runtime.Concat(dependency.Assets.RuntimeTargets.Except(
                dependency.Assets.NativeRuntimeTargets ?? [],
                StringComparer.OrdinalIgnoreCase));

        return assets.Select(Path.GetFileNameWithoutExtension)
            .Where(name => !string.IsNullOrWhiteSpace(name))!;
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

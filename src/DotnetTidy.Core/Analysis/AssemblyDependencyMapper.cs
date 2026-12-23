using System.Reflection;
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
        var identityCandidates = new Dictionary<
            string,
            List<AssemblyOriginCandidate>>(StringComparer.Ordinal);
        List<AnalysisDiagnostic> diagnostics = [];
        var identities = resolvedReferences.Conflicts?.Any(item => item.ItemType == "Reference") == true
            ? new Dictionary<string, AssemblyName>(PathUtilities.Comparer)
            : null;

        foreach (DependencyNode dependency in graph.Nodes.Values)
        {
            ct.ThrowIfCancellationRequested();

            if (dependency.Type == DependencyType.Package)
            {
                AddPackageCandidates(
                    dependency,
                    graph.PackageFolders,
                    pathCandidates,
                    identityCandidates,
                    identities,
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

        foreach (ResolvedAssemblyReference reference in resolvedReferences.References)
        {
            if (reference.Kind is not (ResolvedAssemblyReferenceKind.Framework or
                ResolvedAssemblyReferenceKind.Explicit))
            {
                continue;
            }

            string? identity = TryGetIdentityKey(reference.Path, identities);
            if (identity is not null)
            {
                AddCandidate(
                    identityCandidates,
                    identity,
                    CreateResolvedCandidate(reference));
            }
        }

        var rejections = identities is null ? null : FindRejections(resolvedReferences, pathCandidates, ct);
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

                // Exact path evidence is stronger than identity evidence. Only
                // use the latter when no path-based owner was found.
                if (candidates.Count == 0 &&
                    identityCandidates.TryGetValue(
                        GetIdentityKey(assembly.Identity),
                        out var identityMatches))
                {
                    // A rejected package cannot own a different physical reference by identity alone.
                    foreach (var candidate in identityMatches)
                    {
                        if (candidate.Kind != AssemblyOriginKind.Package || candidate.AssetPath is null ||
                            rejections?.ContainsKey(candidate.AssetPath) != true)
                        {
                            candidates.Add(candidate);
                        }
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
                        $"Assembly '{assembly.Identity}' could not be associated with a reliable origin. " +
                        $"Roslyn path: '{assembly.Path ?? "<none>"}'.")
                ],
                AssemblyMappingStatus.Ambiguous =>
                [
                    new AnalysisDiagnostic(
                        "AssemblyMapping",
                        "DTU1002",
                        AnalysisDiagnosticSeverity.Warning,
                        $"Assembly '{assembly.Identity}' has multiple possible origins: " +
                        string.Join(", ", orderedCandidates.Select(FormatCandidate)) + ".")
                ],
                _ => []
            };

            diagnostics.AddRange(mappingDiagnostics);

            mappings[i] = new AssemblyDependencyMapping(
                assembly,
                status,
                orderedCandidates,
                mappingDiagnostics);
        }

        if (identities is not null && rejections is { Count: > 0 })
        {
            CorrelateSubstitutions(evaluation, resolvedReferences, pathCandidates, mappings, identities, rejections, ct);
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
            ]),
            rejections);
    }

    // Unknown roles can still obscure a competing compile reference.
    private static bool IsPotentialCompileConflict(ReferenceConflict conflict) =>
        conflict.ItemType is not ("CopyLocal" or "Runtime");

    private static Dictionary<string, RejectedCompileAsset> FindRejections(
        ReferenceResolutionAnalysis resolution,
        Dictionary<string, List<AssemblyOriginCandidate>> packages,
        CancellationToken ct)
    {
        var result = new Dictionary<string, RejectedCompileAsset>(PathUtilities.Comparer);
        if (resolution.Status != AnalysisStatus.Success || resolution.Conflicts is null)
        {
            return result;
        }

        foreach (var rejected in resolution.Conflicts.Where(IsPotentialCompileConflict)
                     .GroupBy(item => item.Path, PathUtilities.Comparer))
        {
            ct.ThrowIfCancellationRequested();
            if (rejected.ToArray() is [{ ItemType: "Reference", PackageId: { } id } conflict] &&
                packages.TryGetValue(conflict.Path, out var owners) && owners is [var owner] &&
                string.Equals(owner.DependencyId, id, StringComparison.OrdinalIgnoreCase) &&
                (conflict.PackageVersion is null || conflict.PackageVersion == owner.DependencyVersion) &&
                File.Exists(conflict.Path))
            {
                result[conflict.Path] = new(id, null);
            }
        }

        return result;
    }

    private static void CorrelateSubstitutions(
        EvaluatedTargetFramework evaluation,
        ReferenceResolutionAnalysis resolution,
        Dictionary<string, List<AssemblyOriginCandidate>> packages,
        AssemblyDependencyMapping[] mappings,
        Dictionary<string, AssemblyName> identities,
        Dictionary<string, RejectedCompileAsset> rejections,
        CancellationToken ct)
    {
        // The SDK records losers, not pairs. Require a single package input and a single
        // framework selection in both MSBuild and Roslyn before describing substitution.
        var conflicts = (resolution.Conflicts ?? []).Where(IsPotentialCompileConflict)
            .ToLookup(item => Path.GetFileName(item.Path), StringComparer.OrdinalIgnoreCase);
        var inputs = (resolution.CompileInputs ?? []).ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        var selected = resolution.References.ToLookup(item => Path.GetFileName(item.Path), StringComparer.OrdinalIgnoreCase);
        var observed = mappings.ToLookup(item => item.Assembly.Name, StringComparer.OrdinalIgnoreCase);
        var restored = packages.Keys.ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        HashSet<string> declared = new(StringComparer.OrdinalIgnoreCase);
        foreach (AssemblyReference reference in evaluation.AssemblyReferences)
        {
            declared.Add(reference.Name.Split(',')[0].Trim());
            declared.Add(ReferenceFileName(reference.Name));
            if (reference.HintPath is not null)
            {
                declared.Add(ReferenceFileName(reference.HintPath));
            }
        }

        foreach (var (path, rejection) in rejections)
        {
            ct.ThrowIfCancellationRequested();
            string file = Path.GetFileName(path);
            if (conflicts[file].Count() != 1 || restored[file].Count(File.Exists) != 1 ||
                inputs[file].ToArray() is not [var input] || !PathUtilities.Comparer.Equals(input, path) ||
                selected[file].ToArray() is not [
                {
                    Kind: ResolvedAssemblyReferenceKind.Framework,
                    FrameworkReferenceName: { } framework,
                    ProjectPath: null
                } reference] ||
                string.IsNullOrWhiteSpace(framework) ||
                (reference.FrameworkReferenceVersion is { } version && !Version.TryParse(version, out _)))
            {
                continue;
            }

            if (!identities.TryGetValue(path, out var package) ||
                !identities.TryGetValue(reference.Path, out var target) ||
                package.Name is null || package.Version is null || target.Version is null ||
                !CompatibleIdentities(file, package, target) ||
                declared.Contains(package.Name) || declared.Contains(file) ||
                observed[package.Name].ToArray() is not [
                {
                    Status: AssemblyMappingStatus.Mapped,
                    Candidates: [{ Kind: AssemblyOriginKind.Framework }]
                } mapping] ||
                !PathUtilities.Comparer.Equals(mapping.Assembly.Path, reference.Path) ||
                GetIdentityKey(mapping.Assembly.Identity) != GetIdentityKey(target))
            {
                continue;
            }

            rejections[path] = rejection with
            {
                Substitution = new FrameworkSubstitution(
                    framework, reference.FrameworkReferenceVersion, reference.Path,
                    package.Version.ToString(), target.Version.ToString())
            };
        }

        static string ReferenceFileName(string path) => Path.GetFileName(path.Replace('\\', '/'));
    }

    private static bool CompatibleIdentities(string file, AssemblyName package, AssemblyName target)
    {
        return string.Equals(package.Name, Path.GetFileNameWithoutExtension(file), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(package.Name, target.Name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(package.CultureName, target.CultureName, StringComparison.OrdinalIgnoreCase) &&
            (package.GetPublicKeyToken() ?? []).SequenceEqual(target.GetPublicKeyToken() ?? []);
    }

    private static void AddPackageCandidates(
        DependencyNode dependency,
        IReadOnlyList<string> packageFolders,
        Dictionary<string, List<AssemblyOriginCandidate>> candidates,
        Dictionary<string, List<AssemblyOriginCandidate>> identityCandidates,
        Dictionary<string, AssemblyName>? identities,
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

                string? identity = TryGetIdentityKey(assetPath, identities);
                if (identity is not null)
                {
                    AddCandidate(identityCandidates, identity, candidate);
                }
                else if (File.Exists(assetPath))
                {
                    diagnostics.Add(new AnalysisDiagnostic(
                        "AssemblyMapping",
                        "DTU1005",
                        AnalysisDiagnosticSeverity.Info,
                        $"Assembly identity could not be read from package compile asset " +
                        $"'{assetPath}'. Identity fallback was not used; physical-path " +
                        "matching remains available."));
                }
            }
        }
    }

    private static string GetIdentityKey(string identity)
    {
        try
        {
            return GetIdentityKey(new AssemblyName(identity));
        }
        catch (ArgumentException)
        {
            return identity;
        }
    }

    private static string? TryGetIdentityKey(string path, Dictionary<string, AssemblyName>? identities)
    {
        try
        {
            AssemblyName identity = AssemblyName.GetAssemblyName(path);
            identities?[path] = identity;
            return GetIdentityKey(identity);
        }
        catch (BadImageFormatException)
        {
            return null;
        }
        catch (FileLoadException)
        {
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string GetIdentityKey(AssemblyName identity)
    {
        byte[] token = identity.GetPublicKeyToken() ?? [];
        return string.Join(
            "|",
            identity.Name ?? string.Empty,
            identity.Version?.ToString() ?? string.Empty,
            identity.CultureName ?? string.Empty,
            Convert.ToHexString(token));
    }

    private static string FormatCandidate(AssemblyOriginCandidate candidate)
    {
        string owner = candidate.Kind switch
        {
            AssemblyOriginKind.Package =>
                $"package '{candidate.DependencyId}' ({candidate.AssetPath})",
            AssemblyOriginKind.Project =>
                $"project '{candidate.ProjectPath ?? candidate.DependencyId}'",
            _ => $"{candidate.Kind} ({candidate.AssetPath ?? "<none>"})"
        };

        return owner;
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
            candidates.Add(CreateResolvedCandidate(reference, path));
        }
    }

    private static AssemblyOriginCandidate CreateResolvedCandidate(
        ResolvedAssemblyReference reference,
        string? path = null)
    {
        AssemblyOriginKind kind = reference.Kind switch
        {
            ResolvedAssemblyReferenceKind.Framework => AssemblyOriginKind.Framework,
            ResolvedAssemblyReferenceKind.Explicit => AssemblyOriginKind.ExplicitReference,
            _ => AssemblyOriginKind.Unknown
        };

        return new AssemblyOriginCandidate(
            kind,
            DependencyId: null,
            DependencyVersion: null,
            DependencyType: null,
            path ?? reference.Path,
            ProjectPath: null);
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

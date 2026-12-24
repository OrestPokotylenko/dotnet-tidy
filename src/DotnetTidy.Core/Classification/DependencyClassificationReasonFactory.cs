using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.IO;

namespace DotnetTidy.Core.Classification;

internal static class DependencyClassificationReasonFactory
{
    public static DependencyClassificationReason Create(
        DependencyClassificationReasonCode code,
        DependencyClassificationReasonKind kind,
        string message,
        IEnumerable<DependencyClassificationEvidence>? evidence = null)
    {
        return new DependencyClassificationReason(
            code,
            kind,
            message,
            [.. (evidence ?? [])
                .Distinct()
                .OrderBy(item => item.Kind, StringComparer.Ordinal)
                .ThenBy(item => item.Value, StringComparer.Ordinal)
                .ThenBy(item => item.Detail, StringComparer.Ordinal)]);
    }

    public static DependencyClassificationReason[] Order(
        IEnumerable<DependencyClassificationReason> reasons)
    {
        return [.. reasons
            .Distinct()
            .OrderBy(reason => reason.Code)
            .ThenBy(reason => reason.Message, StringComparer.Ordinal)];
    }

    public static bool IsModificationAllowed(
        string projectPath,
        DependencyDeclaration declaration,
        List<DependencyClassificationReason> reasons)
    {
        bool local = PathUtilities.Comparer.Equals(
            PathUtilities.Normalize(projectPath),
            PathUtilities.Normalize(declaration.DefiningProjectPath));

        if (!local || declaration.Location?.IsImported == true)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.ImportedDeclaration,
                DependencyClassificationReasonKind.Blocking,
                "The dependency declaration is defined outside the evaluated project file."));
        }

        if (declaration.IsImplicit)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.ImplicitDeclaration,
                DependencyClassificationReasonKind.Blocking,
                "The dependency declaration is implicitly defined."));
        }

        return declaration.Identity.IsReliable && local &&
               declaration.Location?.IsImported != true &&
               !declaration.IsImplicit;
    }

    public static void AddPositiveEvidence(
        DependencyNode node,
        DependencyUsage? usage,
        List<DependencyClassificationReason> reasons)
    {
        IEnumerable<DependencyClassificationEvidence> evidence = usage?.Assemblies
            .Where(mapping =>
                mapping.Status == AssemblyMappingStatus.Mapped &&
                mapping.Assembly.IsUsed == true &&
                mapping.Candidates.Count == 1 &&
                string.Equals(
                    mapping.Candidates[0].DependencyId,
                    node.Id,
                    StringComparison.OrdinalIgnoreCase))
            .Select(mapping => new DependencyClassificationEvidence(
                "Assembly",
                mapping.Assembly.Identity,
                mapping.Assembly.Path)) ?? [];

        reasons.Add(Create(
            DependencyClassificationReasonCode.CompileTimeAssemblyUsed,
            DependencyClassificationReasonKind.Supporting,
            "At least one reliably associated compile-time assembly is used.",
            evidence));
    }

    public static void AddPositiveEvidenceIfPresent(
        DependencyNode node,
        DependencyUsage? usage,
        List<DependencyClassificationReason> reasons)
    {
        if (usage?.Assemblies.Any(mapping =>
                mapping.Status == AssemblyMappingStatus.Mapped &&
                mapping.Assembly.IsUsed == true &&
                mapping.Candidates.Count == 1 &&
                string.Equals(
                    mapping.Candidates[0].DependencyId,
                    node.Id,
                    StringComparison.OrdinalIgnoreCase)) == true)
        {
            AddPositiveEvidence(node, usage, reasons);
        }
    }

    public static void AddParticipationEvidence(
        DependencyUsage usage,
        List<DependencyClassificationReason> reasons)
    {
        foreach (DependencyParticipationEvidence evidence in
                 usage.ParticipationEvidence ?? [])
        {
            DependencyClassificationReasonCode code = evidence.Kind switch
            {
                DependencyParticipationKind.MsBuildImport =>
                    DependencyClassificationReasonCode.MsBuildParticipationObserved,
                DependencyParticipationKind.AnalyzerReference =>
                    DependencyClassificationReasonCode.AnalyzerReferenceRegistered,
                DependencyParticipationKind.SourceGenerator =>
                    DependencyClassificationReasonCode.SourceGeneratorDiscovered,
                _ => throw new InvalidOperationException(
                    $"Unsupported participation kind '{evidence.Kind}'.")
            };

            reasons.Add(Create(
                code,
                evidence.IsPositive
                    ? DependencyClassificationReasonKind.Supporting
                    : DependencyClassificationReasonKind.Informational,
                evidence.Detail,
                [new DependencyClassificationEvidence(
                    "Asset",
                    evidence.AssetPath)]));
        }
    }

    public static void AddRuntimeUsageEvidence(
        IEnumerable<RuntimeUsageEvidence> evidence,
        List<DependencyClassificationReason> reasons,
        string targetFramework,
        string? descendant = null,
        bool exclusive = false)
    {
        foreach (RuntimeUsageEvidence item in evidence)
        {
            if (item.Match is not { } match)
            {
                continue;
            }

            string path = descendant is null ? string.Empty : exclusive
                ? $"Only known direct path to '{descendant}'. "
                : $"Alternative direct paths to '{descendant}' exist. ";
            string selection = match.IsCandidate
                ? $"Unselected {match.AssetType} candidate for {match.RuntimeIdentifier}"
                : $"Selected {match.AssetType} asset ({match.RuntimeIdentifier ?? "portable"})";
            reasons.Add(Create(
                descendant is null ? DependencyClassificationReasonCode.RuntimeLoadRequestMatched
                    : DependencyClassificationReasonCode.TransitiveRuntimeLoadRequestMatched,
                DependencyClassificationReasonKind.Supporting,
                $"{path}{item.Detail} Filename match only. Runtime resolution is unverified.",
                [new("Source", item.SourcePath ?? "<unknown>"), new($"{selection} in {targetFramework}", match.Path)]));
        }
    }

    public static void AddRestoreEvidence(
        DependencyNode node,
        List<DependencyClassificationReason> reasons)
    {
        if (node.OmittedDependencyIds is { Count: > 0 } omitted)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.DependencyOmittedFromTarget,
                DependencyClassificationReasonKind.Blocking,
                "Restore lists dependencies without resolved nodes in this target.",
                omitted.Select(id => new DependencyClassificationEvidence("Dependency", id))));
        }

        DependencyAssets assets = node.Assets;
        if (node.Type != DependencyType.Package || !assets.HasLibraryInventory)
        {
            return;
        }

        if (assets.RestoredPackageFiles is not { Count: > 0 } files)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.RestoredPackageFilesUnavailable,
                DependencyClassificationReasonKind.Blocking,
                "The restored package entry has no file list to compare with target assets."));
            return;
        }

        // Compare exact inventory paths. Skip NuGet bookkeeping and give one stable
        // example without inferring why a file was omitted or whether it is used.
        HashSet<string> accountedFor = new(StringComparer.Ordinal)
        {
            ".nupkg.metadata",
            ".signature.p7s",
            $"{node.Id.ToLowerInvariant()}.nuspec",
            $"{node.Id.ToLowerInvariant()}.{node.Version.ToLowerInvariant()}.nupkg.sha512"
        };
        accountedFor.UnionWith(assets.Compile);
        accountedFor.UnionWith(assets.Runtime);
        accountedFor.UnionWith(assets.Native);
        accountedFor.UnionWith(assets.Build);
        accountedFor.UnionWith(assets.BuildTransitive);
        accountedFor.UnionWith(assets.BuildMultiTargeting);
        accountedFor.UnionWith(assets.Analyzers);
        accountedFor.UnionWith(assets.ContentFiles);
        accountedFor.UnionWith(assets.Resources);
        accountedFor.UnionWith(assets.Tools);
        accountedFor.UnionWith(assets.RuntimeTargets.Select(target => target.Path));
        string? example = null;
        string? unsupported = null;
        foreach (string path in files)
        {
            if (!IsPackageRelativePath(path))
            {
                if (unsupported is null || string.CompareOrdinal(path, unsupported) < 0)
                {
                    unsupported = path;
                }
            }
            else if (!accountedFor.Contains(path) && (example is null || string.CompareOrdinal(path, example) < 0))
            {
                example = path;
            }
        }

        if (unsupported is not null)
        {
            string value = string.IsNullOrWhiteSpace(unsupported) ? "<empty or whitespace-only entry>" : unsupported;
            reasons.Add(Create(
                DependencyClassificationReasonCode.UnsupportedPackageFilePath,
                DependencyClassificationReasonKind.Blocking,
                "The restored inventory contains an unsupported package-relative path.",
                [new DependencyClassificationEvidence("Example entry", value)]));
        }

        if (example is not null)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.AdditionalPackageFiles,
                DependencyClassificationReasonKind.Blocking,
                "The restored package lists files outside the asset groups analyzed for this target.",
                [new DependencyClassificationEvidence("Example file", example)]));
        }
    }

    private static bool IsPackageRelativePath(string path)
    {
        // NuGet inventory names use forward slashes regardless of the host OS.
        foreach (char character in path)
        {
            if (char.IsControl(character) || character is '\\' or ':' or '\u2028' or '\u2029')
            {
                return false;
            }
        }

        foreach (Range range in path.AsSpan().Split('/'))
        {
            ReadOnlySpan<char> segment = path.AsSpan(range);
            if (segment.IsWhiteSpace() || segment is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    public static void AddAssetReasons(
        DependencyAssets assets,
        List<DependencyClassificationReason> reasons)
    {
        AddRuntimeAssetReasons(assets, reasons);
        AddAssetReason(assets.Native, DependencyClassificationReasonCode.NativeAssetsPresent, "native", reasons);
        AddAssetReason([.. assets.RuntimeTargets.Select(target => target.Path)],
            DependencyClassificationReasonCode.RuntimeTargetsPresent, "RID-specific candidate", reasons);
        AddAssetReason(assets.Build, DependencyClassificationReasonCode.BuildAssetsPresent, "build", reasons);
        AddAssetReason(assets.BuildTransitive, DependencyClassificationReasonCode.BuildTransitiveAssetsPresent, "build-transitive", reasons);
        AddAssetReason(assets.BuildMultiTargeting, DependencyClassificationReasonCode.BuildMultiTargetingAssetsPresent, "build-multitargeting", reasons);
        AddAssetReason(assets.Analyzers, DependencyClassificationReasonCode.AnalyzerOrSourceGeneratorAssetsPresent, "analyzer or source generator", reasons);
        AddAssetReason(assets.ContentFiles, DependencyClassificationReasonCode.ContentFilesPresent, "content", reasons);
        AddAssetReason(assets.Resources, DependencyClassificationReasonCode.ResourceAssetsPresent, "resource", reasons);
        AddAssetReason(assets.Tools, DependencyClassificationReasonCode.ToolAssetsPresent, "tool", reasons);

        if (!assets.HasLibraryInventory)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.IncompleteLibraryInventory,
                DependencyClassificationReasonKind.Blocking,
                "The restored library inventory is incomplete."));
        }
    }

    private static void AddAssetReason(
        IReadOnlyList<string> assets,
        DependencyClassificationReasonCode code,
        string description,
        List<DependencyClassificationReason> reasons)
    {
        if (assets.Count == 0)
        {
            return;
        }

        reasons.Add(Create(
            code,
            DependencyClassificationReasonKind.Blocking,
            $"The dependency provides {description} assets.",
            assets.Select(asset => new DependencyClassificationEvidence(
                "Asset",
                asset))));
    }

    private static void AddRuntimeAssetReasons(
        DependencyAssets assets,
        List<DependencyClassificationReason> reasons)
    {
        if (assets.Runtime.Count == 0)
        {
            return;
        }

        HashSet<string> syntheticAssets = (assets.SyntheticRuntimeAssets ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        reasons.Add(Create(
            DependencyClassificationReasonCode.RuntimeAssetsPresent,
            DependencyClassificationReasonKind.Blocking,
            "The dependency provides runtime assets.",
            assets.Runtime.Select(asset => new DependencyClassificationEvidence(
                syntheticAssets.Contains(asset)
                    ? "Synthetic project-reference asset"
                    : "Asset",
                asset))));
    }
}

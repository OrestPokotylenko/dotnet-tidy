using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.IO;
using static DotnetTidy.Core.Classification.DependencyClassificationReasonFactory;

namespace DotnetTidy.Core.Classification;

internal static class DependencyDeclarationAggregator
{
    public static DependencyDeclarationClassification[] Aggregate(
        EvaluatedProject project,
        IReadOnlyList<ContextDependencyDeclarations> declarationsByContext,
        IReadOnlyList<ContextDependencyClassification> contextResults,
        IReadOnlyList<DependencyGraphIndex> indexes,
        bool authoritative,
        List<AnalysisDiagnostic> diagnostics,
        CancellationToken ct)
    {
        IOrderedEnumerable<IGrouping<
            DependencyDeclarationIdentity,
            DependencyDeclaration>> declarations = declarationsByContext
                .SelectMany(item => item.Declarations)
                .GroupBy(declaration => declaration.Identity)
                .OrderBy(
                    group => group.Key.CanonicalDefiningFilePath,
                    StringComparer.Ordinal)
                .ThenBy(group => group.Key.SourceLine)
                .ThenBy(group => group.Key.SourceColumn)
                .ThenBy(
                    group => group.Key.CanonicalDependencyId,
                    StringComparer.Ordinal)
                .ThenBy(group => group.Key.Occurrence);
        List<DependencyDeclarationClassification> results = [];
        var outerImports = GetOuterImports(project.OuterBuild, indexes, authoritative, diagnostics, ct);

        foreach (IGrouping<
                     DependencyDeclarationIdentity,
                     DependencyDeclaration> group in declarations)
        {
            ct.ThrowIfCancellationRequested();
            DependencyDeclaration declaration = group.First();
            List<ContextDependencyClassification> declarationContexts =
                contextResults
                    .Where(result => result.DeclarationIdentity == group.Key)
                    .ToList();

            AddAbsentContexts(
                project,
                declaration,
                group.Key,
                declarationContexts);

            ContextDependencyClassification[] orderedContexts = [..
                declarationContexts
                    .OrderBy(
                        result => result.Context.TargetFramework,
                        StringComparer.Ordinal)
                    .ThenBy(
                        result => result.Context.Configuration,
                        StringComparer.Ordinal)
                    .ThenBy(
                        result => result.Context.Platform,
                        StringComparer.Ordinal)
                    .ThenBy(
                        result => result.Context.RuntimeIdentifier,
                        StringComparer.Ordinal)];
            DependencyClassificationReason[] reasons = [.. orderedContexts
                .SelectMany(result => result.Reasons)
                .Distinct()
                .OrderBy(reason => reason.Code)
                .ThenBy(reason => reason.Message, StringComparer.Ordinal)];

            DependencyClassification classification = AggregateClassification(orderedContexts);
            if (declaration.Type == DependencyType.Package &&
                classification != DependencyClassification.Ignored &&
                outerImports.TryGetValue(declaration.Id, out var imports))
            {
                bool consistent = orderedContexts.All(context =>
                    context.Presence == DependencyPresence.Present && context.IsDirectDependency) &&
                    orderedContexts.Select(context => context.Version).Distinct().Count() == 1;
                foreach (var import in imports)
                {
                    var reason = import.Reason;
                    if (reason.Code == DependencyClassificationReasonCode.OuterBuildImportObserved &&
                        (!consistent || group.Key != import.Identity))
                    {
                        reason = Unresolved(declaration.Id, "inconsistent declaration or resolved version", diagnostics);
                    }

                    if (reason.Code == DependencyClassificationReasonCode.OuterBuildImportObserved &&
                        orderedContexts.All(context => context.Classification is
                            DependencyClassification.Used or DependencyClassification.PossiblyUnused))
                    {
                        classification = DependencyClassification.Used;
                    }
                    else if (reason.Kind == DependencyClassificationReasonKind.Blocking &&
                             classification == DependencyClassification.PossiblyUnused)
                    {
                        classification = DependencyClassification.Unknown;
                    }
                    reasons = [.. reasons, reason];
                }
            }

            results.Add(new DependencyDeclarationClassification(
                group.Key,
                declaration.Id,
                classification,
                orderedContexts
                    .Where(result =>
                        result.Presence == DependencyPresence.Present)
                    .All(result => result.IsModificationAllowed),
                orderedContexts,
                reasons,
                declaration.Location?.FilePath));
        }

        return [.. results];
    }

    private sealed record OuterImport(
        DependencyDeclarationIdentity? Identity, DependencyClassificationReason Reason);

    private static Dictionary<string, List<OuterImport>> GetOuterImports(
        EvaluatedOuterBuild? outer,
        IReadOnlyList<DependencyGraphIndex> indexes,
        bool authoritative,
        List<AnalysisDiagnostic> diagnostics,
        CancellationToken ct)
    {
        Dictionary<string, List<OuterImport>> result = new(StringComparer.OrdinalIgnoreCase);
        if (outer is null || indexes.Count == 0)
        {
            return result;
        }

        var declarations = DependencyDeclarationFactory.Create(outer.PackageReferences, [])
            .ToLookup(item => item.Id, StringComparer.OrdinalIgnoreCase);
        // Keep one observation per path and graph until conditional applicability
        // is known. A package can resolve in a context that excludes its build assets.
        var observations = indexes
            .SelectMany(index => ToolingAssetMatcher.Find([index.Graph], outer.ImportedFiles, [], ct))
            .GroupBy(group => group.Key, PathUtilities.Comparer);
        foreach (var observation in observations)
        {
            ct.ThrowIfCancellationRequested();
            var owners = observation.SelectMany(group => group).Distinct().ToArray();
            bool ambiguous = owners.Length != 1 || !owners[0].HasLocation;
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool exclusive = observation.Count() == indexes.Count;
            foreach (var owner in owners)
            {
                foreach (var index in indexes)
                {
                    if (!index.Graph.Nodes.TryGetValue(owner.Id, out var node))
                    {
                        exclusive = false;
                        continue;
                    }

                    ambiguous |= node.Version != owner.Version || node.Type != DependencyType.Package;
                    // A direct owner participates independently of alternative paths to it.
                    string? root = node.IsDirectDependency ? node.Id : index.GetExclusiveDirectRoot(node.Id);
                    if (root is null)
                    {
                        exclusive = false;
                        continue;
                    }

                    roots.Add(root);
                }
            }

            if (ambiguous)
            {
                var reason = Unresolved(observation.Key, "ambiguous or missing package ownership", diagnostics);
                foreach (string root in roots)
                {
                    Add(root, new(null, reason));
                }
                continue;
            }

            // An outer import has no TFM. Never assign it to one of several
            // alternative roots or infer which conditional graph supplied it.
            if (!exclusive || roots.Count != 1)
            {
                continue;
            }

            string id = roots.Single();
            var candidates = declarations[id];
            if (candidates.Count() != 1 || !candidates.Single().Identity.IsReliable)
            {
                Add(id, new(null, Unresolved(observation.Key, "missing or ambiguous outer declaration", diagnostics)));
                continue;
            }

            var match = owners.Single();
            var evidence = new DependencyClassificationEvidence("Asset", match.Asset);
            var importReason = authoritative
                ? Create(DependencyClassificationReasonCode.OuterBuildImportObserved,
                    DependencyClassificationReasonKind.Supporting,
                    "MSBuild imported the package asset during evaluation of the outer build.",
                    [evidence, new DependencyClassificationEvidence("Dependency", match.Id)])
                : Create(DependencyClassificationReasonCode.IncompleteAnalysis,
                    DependencyClassificationReasonKind.Blocking,
                    "Incomplete framework analysis prevents attribution of the outer build import.", [evidence]);
            Add(id, new(candidates.Single().Identity, importReason));
        }

        return result;

        void Add(string id, OuterImport import)
        {
            if (!result.TryGetValue(id, out var imports))
            {
                result.Add(id, imports = []);
            }
            imports.Add(import);
        }
    }

    private static DependencyClassificationReason Unresolved(
        string asset, string detail, List<AnalysisDiagnostic> diagnostics)
    {
        string message = $"Cannot attribute outer build import '{asset}': {detail}.";
        diagnostics.Add(new AnalysisDiagnostic("DependencyUsage", "DTU2015", AnalysisDiagnosticSeverity.Warning, message));
        return Create(DependencyClassificationReasonCode.OuterBuildImportUnresolved,
            DependencyClassificationReasonKind.Blocking, message,
            [new DependencyClassificationEvidence("Diagnostic", "DTU2015")]);
    }

    private static void AddAbsentContexts(
        EvaluatedProject project,
        DependencyDeclaration declaration,
        DependencyDeclarationIdentity identity,
        List<ContextDependencyClassification> declarationContexts)
    {
        foreach (EvaluatedTargetFramework evaluation in project.TargetFrameworks)
        {
            EvaluationContextIdentity context =
                DependencySafetyClassifier.CreateContext(evaluation);

            if (declarationContexts.Any(result => result.Context == context))
            {
                continue;
            }

            declarationContexts.Add(new ContextDependencyClassification(
                context,
                declaration.Id,
                Version: null,
                declaration.Type,
                IsDirectDependency: true,
                identity,
                DependencyPresence.Absent,
                Classification: null,
                IsModificationAllowed: false,
                Reasons:
                [
                    Create(
                        DependencyClassificationReasonCode.DeclarationNotPresentInContext,
                        DependencyClassificationReasonKind.Informational,
                        "The declaration is not present in this evaluated context.")
                ]));
        }
    }

    public static ProjectDependencyClassificationAnalysis Scope(
        ProjectDependencyClassificationAnalysis analysis, ProjectMapping mapping)
    {
        ContextDependencyClassification Bind(ContextDependencyClassification item) =>
            item with
            {
                Context = item.Context with
                {
                    SolutionSelection = mapping.Selection
                },
                Reasons = [.. item.Reasons.Select(ScopeReason)]
            };

        DependencyClassificationReason ScopeReason(DependencyClassificationReason reason) =>
            reason.Code switch
            {
                DependencyClassificationReasonCode.OuterBuildImportObserved or
                DependencyClassificationReasonCode.OuterBuildImportUnresolved => reason with
                {
                    Origin = mapping
                },
                DependencyClassificationReasonCode.NoCompileTimeAssemblyUsed => reason with
                {
                    Message = "No compile-time assembly usage was observed in the analyzed compilation."
                },
                _ => reason
            };

        return analysis with
        {
            Contexts = [.. analysis.Contexts.Select(Bind)],
            Declarations = [.. analysis.Declarations.Select(declaration => declaration with
            {
                Contexts = [.. declaration.Contexts.Select(Bind)],
                Reasons = [.. declaration.Reasons.Select(ScopeReason)]
            })]
        };
    }

    internal static ProjectDependencyClassificationAnalysis Combine(
        string path,
        IEnumerable<ProjectDependencyClassificationAnalysis> analyses,
        IEnumerable<EvaluationContextIdentity> verified,
        CancellationToken ct)
    {
        var inputs = analyses.ToArray();
        var evaluations = verified.Distinct().ToArray();
        List<DependencyDeclarationClassification> declarations = [];
        foreach (var group in inputs.SelectMany(item => item.Declarations).GroupBy(item => item.Identity))
        {
            ct.ThrowIfCancellationRequested();
            var first = group.First();
            var contexts = group.SelectMany(item => item.Contexts).ToList();
            var present = contexts.Select(item => item.Context).ToHashSet();
            // Only successfully verified evaluations can establish absence.
            foreach (var context in evaluations.Where(item => !present.Contains(item)))
            {
                contexts.Add(new(context, first.Id, null, group.Key.Type, true, group.Key,
                    DependencyPresence.Absent, null, false,
                    [Create(DependencyClassificationReasonCode.DeclarationNotPresentInContext,
                        DependencyClassificationReasonKind.Informational,
                        "The declaration is not present in this evaluated context.")]));
            }

            declarations.Add(first with
            {
                Classification = CombineClassifications([.. group.Select(item => item.Classification)]),
                Contexts = [.. contexts.OrderBy(item => item.Context.Configuration, StringComparer.Ordinal)
                    .ThenBy(item => item.Context.Platform, StringComparer.Ordinal)
                    .ThenBy(item => item.Context.TargetFramework, StringComparer.Ordinal)
                    .ThenBy(item => item.Context.RuntimeIdentifier, StringComparer.Ordinal)],
                IsModificationAllowed = group.All(item => item.IsModificationAllowed),
                Reasons = [.. group.SelectMany(item => item.Reasons).Distinct().OrderBy(item => item.Code)]
            });
        }

        return new(path, [.. inputs.SelectMany(item => item.Contexts)], declarations)
        {
            Diagnostics = [.. inputs.SelectMany(item => item.Diagnostics)]
        };
    }

    private static DependencyClassification AggregateClassification(
        IReadOnlyList<ContextDependencyClassification> contexts)
    {
        DependencyClassification[] classifications = [.. contexts
            .Where(result => result.Presence == DependencyPresence.Present)
            .Select(result => result.Classification!.Value)];

        return CombineClassifications(classifications);
    }

    private static DependencyClassification CombineClassifications(DependencyClassification[] classifications)
    {
        if (classifications.Length == 0)
        {
            return DependencyClassification.Unknown;
        }

        if (classifications.All(value =>
                value == DependencyClassification.Ignored))
        {
            return DependencyClassification.Ignored;
        }

        if (classifications.Contains(DependencyClassification.Used))
        {
            return DependencyClassification.Used;
        }

        if (classifications.Contains(DependencyClassification.Unknown) ||
            classifications.Contains(DependencyClassification.Ignored))
        {
            return DependencyClassification.Unknown;
        }

        // The initial static policy deliberately has no safe-removal rule.
        return DependencyClassification.PossiblyUnused;
    }
}

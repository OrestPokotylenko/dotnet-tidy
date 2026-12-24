using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using static DotnetTidy.Core.Classification.DependencyClassificationReasonFactory;

namespace DotnetTidy.Core.Classification;

internal static class DependencyContextClassifier
{
    public static IEnumerable<ContextDependencyClassification> Classify(
        string projectPath,
        EvaluationContextIdentity context,
        IReadOnlyList<DependencyDeclaration> declarations,
        DependencyGraphIndex graphIndex,
        FrameworkDependencyUsageAnalysis usage,
        IReadOnlySet<DependencyDeclarationIdentity>? ignoredDeclarations,
        CancellationToken ct)
    {
        DependencyGraph graph = graphIndex.Graph;
        Dictionary<string, List<DependencyDeclaration>> declarationsByNode =
            DependencyClassificationMatcher.MatchDeclarationsToNodes(
                declarations,
                graph);
        var usageByNode = usage.Dependencies
            .GroupBy(dependency =>
                DependencyClassificationMatcher.CreateUsageKey(
                    dependency.Type,
                    dependency.Id))
            .ToDictionary(group => group.Key, group => group.ToArray());

        HashSet<string> positivelyUsedNodes = graph.Nodes.Values
            .Where(node => DependencyClassificationMatcher.HasReliableOwnUsage(
                node,
                usageByNode) ||
                (usage.Status == AnalysisStatus.Success &&
                 DependencyClassificationMatcher.GetUsage(node, usageByNode)?.HasReliableParticipation == true &&
                 (!declarationsByNode.TryGetValue(node.Id, out var matches) ||
                  (matches.Count == 1 && matches[0].Identity.IsReliable))))
            .Select(node => node.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        IReadOnlyDictionary<string, string> usedDescendantWitnesses =
            graphIndex.FindAncestorsOfAny(positivelyUsedNodes, ct);
        Dictionary<string, List<string>> exclusiveUsedTargetsByRoot =
            GetExclusiveUsedTargetsByRoot(
                graphIndex,
                positivelyUsedNodes);
        // Runtime requests explain paths but never participate in the positive usage traversal.
        var runtimePaths = new Dictionary<string, List<DependencyClassificationReason>>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in graph.Nodes.Values.OrderBy(node => node.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (DependencyClassificationMatcher.GetUsage(target, usageByNode)?.RuntimeUsage is not { Count: > 0 } requests)
            {
                continue;
            }

            string? exclusive = graphIndex.GetExclusiveDirectRoot(target.Id);
            foreach (string ancestor in graphIndex.FindAncestorsOfAny([target.Id], ct).Keys)
            {
                if (!graph.Nodes[ancestor].IsDirectDependency ||
                    string.Equals(ancestor, target.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!runtimePaths.TryGetValue(ancestor, out var reasons))
                {
                    reasons = [];
                    runtimePaths.Add(ancestor, reasons);
                }
                AddRuntimeUsageEvidence(requests, reasons, context.TargetFramework, target.Id,
                    string.Equals(exclusive, ancestor, StringComparison.OrdinalIgnoreCase));
            }
        }

        HashSet<DependencyDeclarationIdentity> emittedDeclarations = [];

        foreach (DependencyNode node in graph.Nodes.Values.OrderBy(
                     node => node.Id,
                     StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            declarationsByNode.TryGetValue(
                node.Id,
                out List<DependencyDeclaration>? matches);

            if (matches is null || matches.Count == 0)
            {
                yield return ClassifyNode(
                    projectPath,
                    context,
                    node,
                    declaration: null,
                    isDeclarationAmbiguous: false,
                    usage.Status,
                    usageByNode,
                    exclusiveUsedTargetsByRoot,
                    usedDescendantWitnesses,
                    runtimePaths.GetValueOrDefault(node.Id),
                    ignoredDeclarations);
                continue;
            }

            bool ambiguous = matches.Count > 1 ||
                matches.Any(match => !match.Identity.IsReliable);

            foreach (DependencyDeclaration declaration in matches)
            {
                emittedDeclarations.Add(declaration.Identity);
                yield return ClassifyNode(
                    projectPath,
                    context,
                    node,
                    declaration,
                    ambiguous,
                    usage.Status,
                    usageByNode,
                    exclusiveUsedTargetsByRoot,
                    usedDescendantWitnesses,
                    runtimePaths.GetValueOrDefault(node.Id),
                    ignoredDeclarations);
            }
        }

        foreach (DependencyDeclaration declaration in declarations.Where(
                     declaration =>
                         !emittedDeclarations.Contains(declaration.Identity)))
        {
            ct.ThrowIfCancellationRequested();
            DependencyUsage? declarationUsage = usage.Dependencies.SingleOrDefault(
                dependency =>
                    DependencyClassificationMatcher.MatchesDeclarationOnlyUsage(
                        declaration,
                        dependency));
            yield return ClassifyDeclarationOnly(
                projectPath,
                context,
                declaration,
                declarationUsage,
                ignoredDeclarations);
        }
    }

    public static ContextDependencyClassification CreateUnavailable(
        EvaluationContextIdentity context,
        DependencyDeclaration declaration,
        IReadOnlySet<DependencyDeclarationIdentity>? ignoredDeclarations,
        DependencyClassificationReason reason)
    {
        bool ignored = ignoredDeclarations?.Contains(declaration.Identity) == true;
        List<DependencyClassificationReason> reasons = [reason];

        if (ignored)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.ExplicitlyIgnored,
                DependencyClassificationReasonKind.Blocking,
                "The declaration was explicitly excluded from classification."));
        }

        return CreateDeclarationResult(
            context,
            declaration,
            Version: null,
            ignored
                ? DependencyClassification.Ignored
                : DependencyClassification.Unknown,
            modificationAllowed: false,
            reasons);
    }

    private static ContextDependencyClassification ClassifyNode(
        string projectPath,
        EvaluationContextIdentity context,
        DependencyNode node,
        DependencyDeclaration? declaration,
        bool isDeclarationAmbiguous,
        AnalysisStatus frameworkStatus,
        IReadOnlyDictionary<string, DependencyUsage[]> usageByNode,
        Dictionary<string, List<string>> exclusiveUsedTargetsByRoot,
        IReadOnlyDictionary<string, string> usedDescendantWitnesses,
        List<DependencyClassificationReason>? runtimePaths,
        IReadOnlySet<DependencyDeclarationIdentity>? ignoredDeclarations)
    {
        List<DependencyClassificationReason> reasons = [];
        DependencyUsage? usage = DependencyClassificationMatcher.GetUsage(
            node,
            usageByNode);
        bool ignored = declaration is not null &&
            ignoredDeclarations?.Contains(declaration.Identity) == true;
        bool modificationAllowed = declaration is not null &&
            IsModificationAllowed(projectPath, declaration, reasons);

        AddAssetReasons(node.Assets, reasons);
        AddRestoreEvidence(node, reasons);

        if (ignored)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.ExplicitlyIgnored,
                DependencyClassificationReasonKind.Blocking,
                "The declaration was explicitly excluded from classification."));
            AddPositiveEvidence(node, usage, reasons);
            return CreateResult(
                context,
                node,
                declaration,
                DependencyClassification.Ignored,
                modificationAllowed,
                reasons);
        }

        if (isDeclarationAmbiguous)
        {
            AddPositiveEvidenceIfPresent(node, usage, reasons);
            reasons.Add(Create(
                DependencyClassificationReasonCode.AmbiguousDeclarationIdentity,
                DependencyClassificationReasonKind.Blocking,
                "The resolved dependency cannot be associated with exactly one reliable declaration identity."));
            return CreateResult(
                context,
                node,
                declaration,
                DependencyClassification.Unknown,
                modificationAllowed: false,
                reasons);
        }

        if (usage is not null)
        {
            AddParticipationEvidence(usage, reasons);
            AddRuntimeUsageEvidence(usage.RuntimeUsage ?? [], reasons, context.TargetFramework);
        }
        if (runtimePaths is not null)
        {
            reasons.AddRange(runtimePaths);
        }

        if (DependencyClassificationMatcher.HasReliableOwnUsage(
                node,
                usageByNode))
        {
            AddPositiveEvidence(node, usage, reasons);
            return CreateResult(
                context,
                node,
                declaration,
                DependencyClassification.Used,
                modificationAllowed,
                reasons);
        }

        if (frameworkStatus == AnalysisStatus.Success && usage?.HasReliableParticipation == true)
        {
            return CreateResult(
                context,
                node,
                declaration,
                DependencyClassification.Used,
                modificationAllowed,
                reasons);
        }

        if (declaration is not null && exclusiveUsedTargetsByRoot.TryGetValue(
                node.Id,
                out List<string>? exclusiveTargets))
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.UsedTransitiveDependencyIsOnlyKnownPath,
                DependencyClassificationReasonKind.Supporting,
                "The declaration is the only known direct path to a used transitive dependency in the current complete graph.",
                exclusiveTargets.Select(target => new DependencyClassificationEvidence(
                    "Dependency",
                    target))));
            return CreateResult(
                context,
                node,
                declaration,
                DependencyClassification.Used,
                modificationAllowed,
                reasons);
        }

        AddAlternativePathReason(
            node,
            declaration,
            usedDescendantWitnesses,
            reasons);

        if (usage is null)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.MissingDependencyEvidence,
                DependencyClassificationReasonKind.Blocking,
                "No dependency usage result matches the resolved dependency."));
            return CreateResult(
                context,
                node,
                declaration,
                DependencyClassification.Unknown,
                modificationAllowed,
                reasons);
        }

        if (usage.Status == DependencyUsageStatus.Unknown ||
            (frameworkStatus != AnalysisStatus.Success && usage.HasReliableParticipation))
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.IncompleteAnalysis,
                DependencyClassificationReasonKind.Blocking,
                "Compile-time dependency usage evidence is incomplete or ambiguous.",
                usage.Diagnostics.Select(diagnostic =>
                    new DependencyClassificationEvidence(
                        "Diagnostic",
                        diagnostic.Id ?? diagnostic.Source,
                        diagnostic.Message))));
            return CreateResult(
                context,
                node,
                declaration,
                DependencyClassification.Unknown,
                modificationAllowed,
                reasons);
        }

        reasons.Add(usage.Status == DependencyUsageStatus.NotApplicable
            ? Create(
                DependencyClassificationReasonCode.NoCompileTimeAssemblies,
                DependencyClassificationReasonKind.Informational,
                "The dependency provides no applicable compile-time assemblies.")
            : Create(
                DependencyClassificationReasonCode.NoCompileTimeAssemblyUsed,
                DependencyClassificationReasonKind.Informational,
                "No compile-time assembly usage was observed by authoritative analysis."));
        reasons.Add(Create(
            DependencyClassificationReasonCode.NoStaticSafeRemovalPolicy,
            DependencyClassificationReasonKind.Blocking,
            "Static evidence does not establish removal safety."));

        return CreateResult(
            context,
            node,
            declaration,
            DependencyClassification.PossiblyUnused,
            modificationAllowed,
            reasons);
    }

    private static ContextDependencyClassification ClassifyDeclarationOnly(
        string projectPath,
        EvaluationContextIdentity context,
        DependencyDeclaration declaration,
        DependencyUsage? usage,
        IReadOnlySet<DependencyDeclarationIdentity>? ignoredDeclarations)
    {
        List<DependencyClassificationReason> reasons = [];
        bool modificationAllowed = IsModificationAllowed(
            projectPath,
            declaration,
            reasons);

        if (ignoredDeclarations?.Contains(declaration.Identity) == true)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.ExplicitlyIgnored,
                DependencyClassificationReasonKind.Blocking,
                "The declaration was explicitly excluded from classification."));
            return CreateDeclarationResult(
                context,
                declaration,
                usage?.Version,
                DependencyClassification.Ignored,
                modificationAllowed,
                reasons);
        }

        if (!declaration.Identity.IsReliable)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.AmbiguousDeclarationIdentity,
                DependencyClassificationReasonKind.Blocking,
                "A reliable declaration identity could not be established."));
            return CreateDeclarationResult(
                context,
                declaration,
                usage?.Version,
                DependencyClassification.Unknown,
                modificationAllowed: false,
                reasons);
        }

        if (declaration.ProjectReference?.ReferenceOutputAssembly == false)
        {
            reasons.Add(Create(
                DependencyClassificationReasonCode.ReferenceOutputAssemblyDisabled,
                DependencyClassificationReasonKind.Blocking,
                "The project reference does not contribute a compilation assembly but may provide other build behavior."));

            if (usage?.Status == DependencyUsageStatus.NotApplicable)
            {
                reasons.Add(Create(
                    DependencyClassificationReasonCode.NoStaticSafeRemovalPolicy,
                    DependencyClassificationReasonKind.Blocking,
                    "Static evidence does not establish removal safety."));
                return CreateDeclarationResult(
                    context,
                    declaration,
                    usage.Version,
                    DependencyClassification.PossiblyUnused,
                    modificationAllowed,
                    reasons);
            }
        }

        reasons.Add(Create(
            DependencyClassificationReasonCode.MissingDependencyEvidence,
            DependencyClassificationReasonKind.Blocking,
            "The declaration could not be matched to complete resolved dependency evidence."));
        return CreateDeclarationResult(
            context,
            declaration,
            usage?.Version,
            DependencyClassification.Unknown,
            modificationAllowed,
            reasons);
    }

    private static Dictionary<string, List<string>> GetExclusiveUsedTargetsByRoot(
        DependencyGraphIndex graphIndex,
        IEnumerable<string> positivelyUsedNodes)
    {
        var targetsByRoot = new Dictionary<string, List<string>>(
            StringComparer.OrdinalIgnoreCase);

        foreach (string usedNode in positivelyUsedNodes.OrderBy(
                     id => id,
                     StringComparer.OrdinalIgnoreCase))
        {
            string? root = graphIndex.GetExclusiveDirectRoot(usedNode);

            if (root is null || string.Equals(
                    root,
                    usedNode,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!targetsByRoot.TryGetValue(root, out List<string>? targets))
            {
                targets = [];
                targetsByRoot.Add(root, targets);
            }

            targets.Add(usedNode);
        }

        return targetsByRoot;
    }

    private static void AddAlternativePathReason(
        DependencyNode node,
        DependencyDeclaration? declaration,
        IReadOnlyDictionary<string, string> usedDescendantWitnesses,
        List<DependencyClassificationReason> reasons)
    {
        if (declaration is null ||
            !usedDescendantWitnesses.TryGetValue(node.Id, out string? witness) ||
            string.Equals(node.Id, witness, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        reasons.Add(Create(
            DependencyClassificationReasonCode.UsedTransitiveDependencyHasAlternativePaths,
            DependencyClassificationReasonKind.Blocking,
            "A used transitive dependency is reachable through this declaration, but alternative direct paths exist in the current graph.",
            [new DependencyClassificationEvidence("Dependency", witness)]));
    }

    private static ContextDependencyClassification CreateResult(
        EvaluationContextIdentity context,
        DependencyNode node,
        DependencyDeclaration? declaration,
        DependencyClassification classification,
        bool modificationAllowed,
        IEnumerable<DependencyClassificationReason> reasons)
    {
        return new ContextDependencyClassification(
            context,
            node.Id,
            node.Version,
            node.Type,
            node.IsDirectDependency,
            declaration?.Identity,
            DependencyPresence.Present,
            classification,
            modificationAllowed,
            Order(reasons));
    }

    private static ContextDependencyClassification CreateDeclarationResult(
        EvaluationContextIdentity context,
        DependencyDeclaration declaration,
        string? Version,
        DependencyClassification classification,
        bool modificationAllowed,
        IEnumerable<DependencyClassificationReason> reasons)
    {
        return new ContextDependencyClassification(
            context,
            declaration.Id,
            Version,
            declaration.Type,
            IsDirectDependency: true,
            declaration.Identity,
            DependencyPresence.Present,
            classification,
            modificationAllowed,
            Order(reasons));
    }
}

using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Evaluation;

namespace DotnetTidy.Core.Domain.Analysis;

// A validated restore and the corresponding observed evaluations. This does not
// attest that the design-time compiler inputs match an independent SDK build.
internal sealed class StructuralEvidence
{
    private readonly ProjectMapping _mapping;

    private StructuralEvidence(ProjectMapping mapping, string assetsPath, string digest,
        IReadOnlyList<EvaluationContextIdentity> evaluations, IReadOnlyDictionary<string, string> artifacts)
    {
        _mapping = mapping;
        AssetsPath = assetsPath;
        SnapshotDigest = digest;
        Evaluations = evaluations;
        Artifacts = artifacts;
    }

    public string AssetsPath
    {
        get;
    }
    public string SnapshotDigest
    {
        get;
    }
    public IReadOnlyList<EvaluationContextIdentity> Evaluations
    {
        get;
    }
    public IReadOnlyDictionary<string, string> Artifacts
    {
        get;
    }

    public static StructuralEvidence Complete(ContextVerifier verifier, EvaluatedProject root,
        ProjectMapping mapping, CancellationToken ct)
    {
        var completed = verifier.Finish(root, mapping, ct);
        return new(mapping, completed.Path, completed.Digest, completed.Identities, completed.Artifacts);
    }

    public bool Matches(ProjectMapping mapping) => ReferenceEquals(_mapping, mapping);

    public StructuralEvidence ForAlias(ProjectMapping alias)
    {
        if (_mapping.Selection is null || alias.Selection != _mapping.Selection ||
            alias.ProjectPath != _mapping.ProjectPath || alias.SolutionPath != _mapping.SolutionPath ||
            alias.Effective != _mapping.Effective || alias.Build != true ||
            alias.SolutionProperties is not { } properties || _mapping.SolutionProperties is not { } original ||
            properties.Count != original.Count || original.Any(pair => properties.GetValueOrDefault(pair.Key) != pair.Value))
        {
            throw new InvalidDataException("Solution context is not an alias of this evaluation.");
        }
        return new(alias, AssetsPath, SnapshotDigest, Evaluations, Artifacts);
    }
}

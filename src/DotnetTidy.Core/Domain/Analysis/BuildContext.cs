using System.Collections.Frozen;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Discovery;
using DotnetTidy.Core.IO;

namespace DotnetTidy.Core.Domain.Analysis;

internal sealed record BuildContext(string Configuration, string Platform)
{
    public static BuildContext? Parse(string value)
    {
        string[] parts = value.Split('|', StringSplitOptions.TrimEntries);
        return parts.Length == 2 && parts.All(part => part.Length > 0 && !part.Any(char.IsControl))
            ? new(parts[0], parts[1]) : null;
    }

    public override string ToString() => $"{Configuration}|{Platform}";
}

internal enum RemovalCoverage
{
    Unknown,
    Incomplete,
    Complete
}

internal enum ContextStatus
{
    Satisfied,
    Missing,
    Failed,
    Unsupported,
    Excluded
}

internal sealed class ProjectMapping
{
    private ProjectMapping(string project, BuildContext requested, BuildContext? effective, bool? build,
        string? problem, string? solution = null, BuildContext? selection = null,
        IReadOnlyDictionary<string, string>? properties = null)
    {
        ProjectPath = Path.GetFullPath(project);
        Requested = requested;
        Effective = effective;
        Build = build;
        Problem = problem;
        SolutionPath = solution;
        Selection = selection;
        SolutionProperties = properties;
    }

    public string ProjectPath
    {
        get;
    }
    public string? SolutionPath
    {
        get;
    }
    public BuildContext Requested
    {
        get;
    }
    public BuildContext? Effective
    {
        get;
    }
    public bool? Build
    {
        get;
    }
    public string? Problem
    {
        get;
    }
    public BuildContext? Selection
    {
        get;
    }
    public IReadOnlyDictionary<string, string>? SolutionProperties
    {
        get;
    }

    public static ProjectMapping Standalone(string project, BuildContext requested) =>
        new(project, requested, requested, true, null);

    public static ProjectMapping Missing(string project, BuildContext requested, string problem) =>
        new(project, requested, null, null, problem);

    public static bool SamePlatform(string left, string right) =>
        left == right || IsAnyCpu(left) && IsAnyCpu(right);

    private static bool IsAnyCpu(string value) =>
        value.Equals("Any CPU", StringComparison.OrdinalIgnoreCase) || value.Equals("AnyCPU", StringComparison.OrdinalIgnoreCase);

    public static ProjectMapping Candidate(string solution, string project, BuildContext requested,
        BuildContext selection, BuildContext expected)
    {
        if (!requested.Configuration.Equals(selection.Configuration, StringComparison.OrdinalIgnoreCase) ||
            !(requested.Platform.Equals(selection.Platform, StringComparison.OrdinalIgnoreCase) ||
                SamePlatform(requested.Platform, selection.Platform)))
        {
            return Missing(project, requested, "Solution selection differs from request.");
        }
        return new(project, requested, expected, true, null, Path.GetFullPath(solution), selection);
    }

    // Only the reader that resolved the selection can issue an exclusion.
    public static ProjectMapping Excluded(Core.Discovery.SolutionReader reader, string project,
        BuildContext requested, BuildContext selection, BuildContext expected) =>
        new(project, requested, expected, false, null, reader.SolutionPath, selection);

    public ProjectMapping Reconcile(Core.Evaluation.SolutionProperties entry)
    {
        var sdk = entry.Effective;
        var properties = entry.Properties;
        if (Build != true || Selection != entry.Selection || Effective is null ||
            !PathUtilities.Comparer.Equals(entry.Project, ProjectPath) || sdk.Configuration != Effective.Configuration ||
            !SamePlatform(sdk.Platform, Effective.Platform) || SolutionPath is null ||
            properties.GetValueOrDefault("BuildingSolutionFile") != "true" ||
            !PathUtilities.Comparer.Equals(properties.GetValueOrDefault("SolutionPath"), SolutionPath) ||
            string.IsNullOrEmpty(properties.GetValueOrDefault("CurrentSolutionConfigurationContents")))
        {
            return Missing(ProjectPath, Requested, "No matching SDK solution entry point.");
        }

        return new(ProjectPath, Requested, sdk, true, null, SolutionPath, Selection,
            properties.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
    }

    public bool AppliesTo(ResolvedTarget target, string project) =>
        PathUtilities.Comparer.Equals(project, ProjectPath) && Problem is null && Effective is not null &&
        BuildContext.Parse(Effective.ToString()) == Effective &&
        (target.Type == TargetType.Project
            ? SolutionPath is null && PathUtilities.Comparer.Equals(target.Path, ProjectPath) && Requested == Effective && Build == true
            : PathUtilities.Comparer.Equals(target.Path, SolutionPath) && Selection is not null &&
                (Build == false || SolutionProperties is not null));
}

internal sealed record ContextOutcome(ProjectMapping Mapping, ContextStatus Status, string? Reason = null)
{
    public IReadOnlyList<EvaluationContextIdentity> Evaluations { get; init; } = [];
    public StructuralEvidence? Evidence
    {
        get; private init;
    }

    public static ContextOutcome Satisfied(ProjectMapping mapping, StructuralEvidence evidence)
    {
        if (!evidence.Matches(mapping))
        {
            throw new InvalidDataException("Restore evidence does not belong to this project mapping.");
        }
        return new(mapping, ContextStatus.Satisfied)
        {
            Evidence = evidence,
            Evaluations = evidence.Evaluations
        };
    }

    public ContextOutcome ForAlias(ProjectMapping mapping)
    {
        if (Evidence is null)
        {
            return this with { Mapping = mapping };
        }
        if (Status != ContextStatus.Satisfied || Reason is not null || !Evidence.Matches(Mapping) ||
            !Evaluations.SequenceEqual(Evidence.Evaluations))
        {
            throw new InvalidDataException("Cannot share a failed or inconsistent observation.");
        }
        return Satisfied(mapping, Evidence.ForAlias(mapping));
    }
}

using System.Collections.Frozen;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;

namespace DotnetTidy.Core.Domain.Exclusions;

internal sealed record TidyIgnoreRule(string Pattern, int Line)
{
    public bool IsExclusion => Pattern[0] != '!';
}

internal sealed record DependencyExclusionResult(
    string? SourcePath,
    bool IsValid,
    int RuleCount,
    FrozenDictionary<string, TidyIgnoreRule> Matches)
{
    public static DependencyExclusionResult Empty
    {
        get;
    } = new(null, true, 0, FrozenDictionary<string, TidyIgnoreRule>.Empty);

    public TidyIgnoreRule? Match(DependencyDeclarationClassification declaration) =>
        declaration.Identity.Type == DependencyType.Package
            ? Matches.GetValueOrDefault(declaration.Id)
            : null;

    public bool AllowsConsideration(DependencyDeclarationClassification declaration) =>
        IsValid && Match(declaration)?.IsExclusion != true;
}

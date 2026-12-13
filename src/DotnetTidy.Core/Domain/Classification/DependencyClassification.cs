namespace DotnetTidy.Core.Domain.Classification;

internal enum DependencyClassification
{
    Used,
    SafeToRemove,
    PossiblyUnused,
    Unknown,
    Ignored
}

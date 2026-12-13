namespace DotnetTidy.Core.Domain.Analysis;

internal enum AssemblyOriginKind
{
    Package,
    Project,
    Framework,
    ExplicitReference,
    Unknown
}

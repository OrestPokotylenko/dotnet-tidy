using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.IO;
using NuGet.Common;
using NuGet.ProjectModel;

namespace DotnetTidy.Core.Analysis.Roslyn;

internal static class AssetsDiagnosticReader
{
    public static IReadOnlyList<AnalysisDiagnostic> Read(
        string projectPath,
        EvaluatedTargetFramework framework)
    {
        try
        {
            LockFile assets = new LockFileFormat().Read(
                Path.GetFullPath(framework.AssetsFilePath));
            string restoredProject = assets.PackageSpec?.RestoreMetadata?.ProjectPath
                ?? throw new InvalidDataException("Restore project path is missing.");
            if (!PathUtilities.Comparer.Equals(
                Path.GetFullPath(restoredProject), Path.GetFullPath(projectPath)))
            {
                throw new InvalidDataException("Assets file belongs to a different project.");
            }

            LockFileTarget[] matchingTargets = [.. assets.Targets.Where(target =>
                string.Equals(target.TargetFramework.GetShortFolderName(),
                    framework.TargetFramework, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(target.RuntimeIdentifier, framework.RuntimeIdentifier,
                    StringComparison.OrdinalIgnoreCase))];
            if (matchingTargets.Length != 1)
            {
                throw new InvalidDataException("Restore target graph is missing or ambiguous.");
            }

            var targetNames = assets.Targets.Select(target => target.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<AnalysisDiagnostic> diagnostics = [];
            foreach (IAssetsLogMessage message in assets.LogMessages)
            {
                if (string.IsNullOrWhiteSpace(message.ProjectPath) ||
                    string.IsNullOrWhiteSpace(message.Message) ||
                    !PathUtilities.Comparer.Equals(
                        Path.GetFullPath(message.ProjectPath), Path.GetFullPath(projectPath)))
                {
                    throw new InvalidDataException("Assets diagnostic has missing or mismatched project ownership.");
                }

                IReadOnlyList<string>? graphs = message.TargetGraphs;
                if (graphs is not null && graphs.Any(graph => !targetNames.Contains(graph)))
                {
                    throw new InvalidDataException("Assets diagnostic refers to an unknown target graph.");
                }

                if (graphs is { Count: > 0 } &&
                    !graphs.Contains(matchingTargets[0].Name, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                string code = message.Code.ToString();
                string source = ClassifySource(code);
                diagnostics.Add(new AnalysisDiagnostic(
                    source,
                    code,
                    message.Level switch
                    {
                        LogLevel.Error => AnalysisDiagnosticSeverity.Error,
                        LogLevel.Warning => AnalysisDiagnosticSeverity.Warning,
                        _ => AnalysisDiagnosticSeverity.Info
                    },
                    message.Message,
                    projectPath,
                    framework.TargetFramework,
                    framework.RuntimeIdentifier));
            }

            return diagnostics;
        }
        catch (Exception exception) when (exception is not
            OperationCanceledException and not OutOfMemoryException)
        {
            return [new AnalysisDiagnostic(
                "NuGetAssets", "DTA5002", AnalysisDiagnosticSeverity.Error,
                $"Assets diagnostics could not be verified: {exception.Message}",
                projectPath, framework.TargetFramework, framework.RuntimeIdentifier)];
        }
    }

    internal static string ClassifySource(string code) => code switch
    {
        "NU1901" or "NU1902" or "NU1903" or "NU1904" => "NuGetAudit",
        "NU1900" or "NU1905" => "NuGetAuditAvailability",
        _ => "NuGetAssets"
    };
}

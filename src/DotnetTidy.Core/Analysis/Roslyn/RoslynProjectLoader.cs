using System.Collections.Concurrent;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace DotnetTidy.Core.Analysis.Roslyn;

internal static class RoslynProjectLoader
{
    public static async Task<RoslynProjectLoadResult> LoadAsync(
        string projectPath,
        EvaluatedTargetFramework framework,
        CancellationToken ct)
    {
        var diagnostics = new ConcurrentQueue<AnalysisDiagnostic>();
        MSBuildWorkspace? workspace = null;

        try
        {
            Dictionary<string, string> globalProperties = new()
            {
                ["TargetFramework"] = framework.TargetFramework,
                ["Configuration"] = framework.Configuration,
                ["Platform"] = framework.Platform,
                // ResolvePackageAssets replays restore diagnostics as opaque
                // workspace failures. Read their structured source separately.
                ["EmitAssetsLogMessages"] = "false"
            };

            if (framework.RuntimeIdentifier is not null)
            {
                globalProperties["RuntimeIdentifier"] =
                    framework.RuntimeIdentifier;
            }

            workspace = MSBuildWorkspace.Create(globalProperties);
            workspace.RegisterWorkspaceFailedHandler(args =>
                diagnostics.Enqueue(ConvertDiagnostic(args.Diagnostic)));

            Project project = await workspace.OpenProjectAsync(
                projectPath,
                progress: null,
                ct).ConfigureAwait(false);

            return new RoslynProjectLoadResult(
                workspace,
                project,
                diagnostics);
        }
        catch (OperationCanceledException)
        {
            workspace?.Dispose();
            throw;
        }
        catch (Exception exception)
        {
            workspace?.Dispose();
            diagnostics.Enqueue(new AnalysisDiagnostic(
                Source: "MSBuildWorkspace",
                Id: null,
                Severity: AnalysisDiagnosticSeverity.Error,
                Message: exception.Message));

            return new RoslynProjectLoadResult(
                workspace: null,
                project: null,
                diagnostics);
        }
    }

    private static AnalysisDiagnostic ConvertDiagnostic(
        WorkspaceDiagnostic diagnostic)
    {
        AnalysisDiagnosticSeverity severity = diagnostic.Kind switch
        {
            WorkspaceDiagnosticKind.Failure =>
                AnalysisDiagnosticSeverity.Error,
            WorkspaceDiagnosticKind.Warning =>
                AnalysisDiagnosticSeverity.Warning,
            _ => AnalysisDiagnosticSeverity.Warning
        };

        return new AnalysisDiagnostic(
            Source: "MSBuildWorkspace",
            Id: null,
            Severity: severity,
            Message: diagnostic.Message);
    }
}

using System.Collections.Concurrent;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.IO;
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
                ["Configuration"] = framework.Configuration,
                ["Platform"] = framework.Platform,
                // ResolvePackageAssets replays restore diagnostics as opaque
                // workspace failures. Read their structured source separately.
                ["EmitAssetsLogMessages"] = "false"
            };

            if (framework.Inputs?.SolutionProperties is { } solution)
            {
                foreach (var pair in solution)
                {
                    globalProperties.Add(pair.Key, pair.Value);
                }
            }

            if (framework.RuntimeIdentifier is not null)
            {
                globalProperties["RuntimeIdentifier"] =
                    framework.RuntimeIdentifier;
            }

            workspace = MSBuildWorkspace.Create(globalProperties);
            workspace.RegisterWorkspaceFailedHandler(args =>
                diagnostics.Enqueue(ConvertDiagnostic(args.Diagnostic)));

            // A global TargetFramework would also override compatible referenced projects.
            Project opened = await workspace.OpenProjectAsync(
                projectPath,
                progress: null,
                ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            Project project = SelectProject(opened.Solution, projectPath, framework);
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

    private static Project SelectProject(
        Solution solution,
        string projectPath,
        EvaluatedTargetFramework framework)
    {
        // Match the evaluated output even when generated analyzer configuration is disabled.
        // The output need not exist on disk after restore.
        string fullPath = Path.GetFullPath(projectPath);
        if (string.IsNullOrWhiteSpace(framework.TargetPath))
        {
            throw new InvalidOperationException(
                $"MSBuild did not provide TargetPath for '{fullPath}' targeting '{framework.TargetFramework}'.");
        }

        Project? match = null;
        foreach (Project candidate in solution.Projects)
        {
            if (!PathUtilities.Comparer.Equals(candidate.FilePath, fullPath) ||
                !PathUtilities.Comparer.Equals(candidate.OutputFilePath, framework.TargetPath))
            {
                continue;
            }

            if (match is not null)
            {
                throw new InvalidOperationException(
                    $"Multiple Roslyn projects for '{fullPath}' share the output '{framework.TargetPath}' for '{framework.TargetFramework}'.");
            }

            match = candidate;
        }

        if (match is null)
        {
            throw new InvalidOperationException(
                $"No Roslyn project matched '{fullPath}' for '{framework.TargetFramework}' at output '{framework.TargetPath}'.");
        }

        if (match.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(
                "build_property.TargetFramework", out string? targetFramework) &&
            !string.Equals(targetFramework, framework.TargetFramework, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Roslyn reported '{targetFramework}' for '{fullPath}' instead of the requested '{framework.TargetFramework}'.");
        }

        return match;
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

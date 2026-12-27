using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.IO;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;

namespace DotnetTidy.Core.Evaluation;

internal static class ResolvedAssemblyReferenceReader
{
    public static async Task<ReferenceResolutionAnalysis> ReadAsync(
        string projectPath,
        EvaluatedTargetFramework evaluation,
        CancellationToken ct = default)
    {
        MSBuildInitializer.EnsureInitialized();
        ct.ThrowIfCancellationRequested();

        List<ResolvedAssemblyReference> references =
            GetHintPathReferences(evaluation);
        List<AnalysisDiagnostic> diagnostics = [];

        try
        {
            BuildResult result = await ExecuteResolveReferencesAsync(
                projectPath,
                evaluation,
                ct).ConfigureAwait(false);

            if (result.OverallResult != BuildResultCode.Success ||
                result.ProjectStateAfterBuild is null)
            {
                diagnostics.Add(new AnalysisDiagnostic(
                    "MSBuild",
                    "DTU4001",
                    AnalysisDiagnosticSeverity.Error,
                    $"MSBuild could not resolve assembly references for '{evaluation.TargetFramework}'" +
                    FormatRuntimeIdentifier(evaluation.RuntimeIdentifier) + "."));

                return CreateResult(
                    evaluation,
                    AnalysisStatus.Incomplete,
                    references,
                    diagnostics);
            }

            HashSet<string> declaredReferences = evaluation.AssemblyReferences
                .Select(reference => reference.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (ProjectItemInstance item in
                     result.ProjectStateAfterBuild.GetItems("ReferencePath"))
            {
                ct.ThrowIfCancellationRequested();
                string path = GetReferencePath(item);

                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                references.Add(new ResolvedAssemblyReference(
                    PathUtilities.Normalize(path),
                    GetReferenceKind(item, declaredReferences),
                    GetOptionalMetadata(item, "MSBuildSourceProjectFile"),
                    GetOptionalMetadata(item, "OriginalItemSpec"),
                    GetOptionalMetadata(item, "FrameworkReferenceName"),
                    GetOptionalMetadata(item, "FrameworkReferenceVersion")));
            }

            ReferenceConflict[] conflicts = ReadConflicts(result.ProjectStateAfterBuild,
                Path.GetDirectoryName(Path.GetFullPath(projectPath))!, ct);
            return CreateResult(
                evaluation,
                AnalysisStatus.Success,
                references,
                diagnostics) with
            {
                Conflicts = conflicts,
                CompileInputs = conflicts.Any(item => item.ItemType == "Reference")
                    ? [.. result.ProjectStateAfterBuild.GetItems("ResolvedCompileFileDefinitions")
                        .Select(item => item.EvaluatedInclude)]
                    : []
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            diagnostics.Add(new AnalysisDiagnostic(
                "MSBuild",
                "DTU4002",
                AnalysisDiagnosticSeverity.Error,
                $"Assembly reference resolution failed: {exception.Message}"));

            return CreateResult(
                evaluation,
                AnalysisStatus.Incomplete,
                references,
                diagnostics);
        }
    }

    private static ReferenceConflict[] ReadConflicts(
        ProjectInstance project,
        string projectDirectory,
        CancellationToken ct)
    {
        List<ReferenceConflict> conflicts = [];
        foreach (ProjectItemInstance item in project.GetItems("_ConflictPackageFiles"))
        {
            ct.ThrowIfCancellationRequested();
            string itemType = item.GetMetadataValue("ConflictItemType");
            try
            {
                string path = GetOptionalMetadata(item, "FullPath") ?? item.EvaluatedInclude;
                conflicts.Add(new ReferenceConflict(
                    PathUtilities.Normalize(path, projectDirectory),
                    GetOptionalMetadata(item, "NuGetPackageId"),
                    GetOptionalMetadata(item, "NuGetPackageVersion"),
                    itemType));
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or InvalidOperationException)
            {
                // A malformed competitor can block a unique match, but cannot prove rejection.
                string file = Path.GetFileName(item.EvaluatedInclude.Replace('\\', '/'));
                conflicts.Add(new ReferenceConflict(file, null, null, itemType));
            }
        }

        return [.. conflicts.Distinct().OrderBy(item => item.Path, StringComparer.Ordinal)];
    }

    internal static async Task<BuildResult> ExecuteResolveReferencesAsync(
        string projectPath,
        EvaluatedTargetFramework evaluation,
        CancellationToken ct,
        bool compilerArguments = false)
    {
        Dictionary<string, string?> globalProperties = new()
        {
            ["TargetFramework"] = evaluation.TargetFramework,
            ["Configuration"] = evaluation.Configuration,
            ["Platform"] = evaluation.Platform,
            ["DesignTimeBuild"] = "true",
            ["BuildingInsideVisualStudio"] = "true",
            ["BuildProjectReferences"] = "false",
            ["SkipCompilerExecution"] = "true"
        };

        if (compilerArguments)
        {
            globalProperties.Remove("DesignTimeBuild");
            globalProperties.Remove("BuildingInsideVisualStudio");
            globalProperties["ProvideCommandLineArgs"] = "true";
            // Request arguments even when an existing output would skip CoreCompile.
            globalProperties["NonExistentFile"] = Path.Combine(evaluation.Inputs!.IntermediateDirectory, Path.GetRandomFileName());
        }

        if (evaluation.Inputs?.SolutionProperties is { } solution)
        {
            foreach (var pair in solution)
            {
                globalProperties.Add(pair.Key, pair.Value);
            }
        }

        if (evaluation.RuntimeIdentifier is not null)
        {
            globalProperties["RuntimeIdentifier"] =
                evaluation.RuntimeIdentifier;
        }

        using ProjectCollection collection = new();
        BuildRequestData request = new(
            Path.GetFullPath(projectPath),
            globalProperties,
            toolsVersion: null,
            targetsToBuild: compilerArguments ? ["Compile"] : ["ResolveReferences"],
            hostServices: null,
            BuildRequestDataFlags.ProvideProjectStateAfterBuild);
        var manager = new BuildManager("DotnetTidy reference resolution");
        var completion = new TaskCompletionSource<BuildResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        manager.BeginBuild(new BuildParameters(collection));

        try
        {
            BuildSubmission submission = manager.PendBuildRequest(request);
            using CancellationTokenRegistration registration = ct.Register(
                manager.CancelAllSubmissions);

            submission.ExecuteAsync(
                completedSubmission =>
                {
                    BuildResult? result = completedSubmission.BuildResult;

                    if (result is null)
                    {
                        completion.TrySetException(new InvalidOperationException(
                            "MSBuild completed without a build result."));
                    }
                    else
                    {
                        completion.TrySetResult(result);
                    }
                },
                context: null);

            BuildResult result = await completion.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            manager.EndBuild();
        }
    }

    private static List<ResolvedAssemblyReference> GetHintPathReferences(
        EvaluatedTargetFramework evaluation)
    {
        List<ResolvedAssemblyReference> references = [];

        foreach (AssemblyReference reference in evaluation.AssemblyReferences)
        {
            if (reference.HintPath is null)
            {
                continue;
            }

            string definingDirectory = Path.GetDirectoryName(
                reference.DefiningProjectPath)
                ?? throw new InvalidDataException(
                    $"Defining project directory is missing for reference '{reference.Name}'.");
            string path = PathUtilities.Normalize(
                reference.HintPath,
                definingDirectory);

            references.Add(new ResolvedAssemblyReference(
                path,
                ResolvedAssemblyReferenceKind.Explicit,
                ProjectPath: null,
                reference.Name));
        }

        return references;
    }

    private static ResolvedAssemblyReferenceKind GetReferenceKind(
        ProjectItemInstance item,
        HashSet<string> declaredReferences)
    {
        string referenceSourceTarget =
            item.GetMetadataValue("ReferenceSourceTarget");
        string resolvedFrom = item.GetMetadataValue("ResolvedFrom");
        string frameworkReferenceName =
            item.GetMetadataValue("FrameworkReferenceName");

        if (!string.IsNullOrWhiteSpace(frameworkReferenceName) ||
            string.Equals(
                referenceSourceTarget,
                "ResolveTargetingPackAssets",
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                resolvedFrom,
                "{TargetFrameworkDirectory}",
                StringComparison.OrdinalIgnoreCase))
        {
            return ResolvedAssemblyReferenceKind.Framework;
        }

        if (!string.IsNullOrWhiteSpace(
                item.GetMetadataValue("NuGetPackageId")))
        {
            return ResolvedAssemblyReferenceKind.Unknown;
        }

        if (!string.IsNullOrWhiteSpace(
                item.GetMetadataValue("MSBuildSourceProjectFile")))
        {
            return ResolvedAssemblyReferenceKind.Project;
        }

        string originalItemSpec = item.GetMetadataValue("OriginalItemSpec");
        return declaredReferences.Contains(originalItemSpec)
            ? ResolvedAssemblyReferenceKind.Explicit
            : ResolvedAssemblyReferenceKind.Unknown;
    }

    private static string GetReferencePath(ProjectItemInstance item)
    {
        string fullPath = item.GetMetadataValue("FullPath");
        return string.IsNullOrWhiteSpace(fullPath)
            ? item.EvaluatedInclude
            : fullPath;
    }

    private static string? GetOptionalMetadata(
        ProjectItemInstance item,
        string name)
    {
        string value = item.GetMetadataValue(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static ReferenceResolutionAnalysis CreateResult(
        EvaluatedTargetFramework evaluation,
        AnalysisStatus status,
        IEnumerable<ResolvedAssemblyReference> references,
        IEnumerable<AnalysisDiagnostic> diagnostics)
    {
        return new ReferenceResolutionAnalysis(
            evaluation.TargetFramework,
            evaluation.Configuration,
            evaluation.Platform,
            evaluation.RuntimeIdentifier,
            status,
            [.. references
                .Distinct()
                .OrderBy(reference => reference.Path, StringComparer.Ordinal)
                .ThenBy(reference => reference.Kind)],
            [.. diagnostics
                .Distinct()
                .OrderBy(diagnostic => diagnostic.Severity)
                .ThenBy(diagnostic => diagnostic.Source, StringComparer.Ordinal)
                .ThenBy(diagnostic => diagnostic.Id, StringComparer.Ordinal)
                .ThenBy(diagnostic => diagnostic.Message, StringComparer.Ordinal)]);
    }

    private static string FormatRuntimeIdentifier(string? runtimeIdentifier)
    {
        return runtimeIdentifier is null
            ? string.Empty
            : $" and runtime identifier '{runtimeIdentifier}'";
    }
}

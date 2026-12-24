using DotnetTidy.Core.Analysis.Roslyn;
using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Discovery;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Discovery;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.Core.Exclusions;
using DotnetTidy.Core.IO;
using Microsoft.Build.Exceptions;
using NuGet.ProjectModel;

namespace DotnetTidy.Core.Analysis;

internal static class DependencyAnalysisCoordinator
{
    public static async Task<DependencyAnalysisResult> AnalyzeAsync(
        DependencyAnalysisRequest request,
        Action<AnalysisProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkingDirectory);
        ct.ThrowIfCancellationRequested();

        ResolvedTarget target = ResolveTarget(request);
        TidyIgnorePolicy policy = await TidyIgnorePolicy.LoadAsync(target.Path, ct).ConfigureAwait(false);
        progress?.Invoke(new AnalysisProgress(
            AnalysisProgressStage.TargetResolved,
            ProjectPath: target.Path,
            CompletedProjects: 0,
            TotalProjects: 0));

        IReadOnlyList<SolutionProjectEntry> entries =
            await GetProjectEntriesAsync(target, ct).ConfigureAwait(false);

        if (entries.Count == 0)
        {
            throw new TargetSelectionException(
                $"No projects were found in '{target.Path}'.");
        }

        progress?.Invoke(new AnalysisProgress(
            AnalysisProgressStage.SolutionRead,
            ProjectPath: target.Path,
            CompletedProjects: 0,
            entries.Count));

        List<ProjectAnalysisResult> results = [];
        List<SolutionProjectEntry> analyzableEntries = [];

        foreach (SolutionProjectEntry entry in entries
                     .DistinctBy(entry => entry.Path, PathUtilities.Comparer)
                     .OrderBy(entry => entry.Path, StringComparer.Ordinal))
        {
            if (!entry.IsSupported)
            {
                results.Add(CreateUnavailableProject(
                    entry.Path,
                    isSupported: false,
                    $"Project type '{Path.GetExtension(entry.Path)}' is not supported. Only C# project files are analyzed."));
            }
            else if (!File.Exists(entry.Path))
            {
                results.Add(CreateUnavailableProject(
                    entry.Path,
                    isSupported: true,
                    "The project file referenced by the selected target was not found."));
            }
            else
            {
                analyzableEntries.Add(entry);
            }
        }

        if (analyzableEntries.Count > 0)
        {
            MSBuildInitializer.Initialize(target.Path);
        }

        int completedProjects = results.Count;
        int totalProjects = results.Count + analyzableEntries.Count;

        foreach (SolutionProjectEntry entry in analyzableEntries)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(new AnalysisProgress(
                AnalysisProgressStage.ProjectStarted,
                entry.Path,
                completedProjects,
                totalProjects));

            ProjectAnalysisResult result = await AnalyzeProjectAsync(
                entry.Path,
                progress,
                completedProjects,
                totalProjects,
                ct).ConfigureAwait(false);

            results.Add(result);
            completedProjects++;
            progress?.Invoke(new AnalysisProgress(
                AnalysisProgressStage.ProjectCompleted,
                entry.Path,
                completedProjects,
                totalProjects));
        }

        ProjectAnalysisResult[] orderedResults = [.. results
            .OrderBy(result => result.ProjectPath, StringComparer.Ordinal)];

        return new DependencyAnalysisResult(
            target,
            MSBuildInitializer.Instance,
            DependencyAnalysisResult.CalculateCompletion(orderedResults),
            orderedResults,
            Diagnostics: policy.Error is { } error ? [error] : [])
        {
            Exclusions = policy.Evaluate(orderedResults, ct)
        };
    }

    private static ResolvedTarget ResolveTarget(
        DependencyAnalysisRequest request)
    {
        try
        {
            return TargetResolver.Resolve(
                request.WorkingDirectory,
                request.ProjectPath,
                request.SolutionPath);
        }
        catch (Exception exception) when (exception is
            ArgumentException or
            DirectoryNotFoundException or
            FileNotFoundException or
            InvalidOperationException)
        {
            throw new TargetSelectionException(
                exception.Message,
                exception);
        }
    }

    private static async Task<IReadOnlyList<SolutionProjectEntry>>
        GetProjectEntriesAsync(
        ResolvedTarget target,
        CancellationToken ct)
    {
        if (target.Type == TargetType.Project)
        {
            return [new SolutionProjectEntry(target.Path, IsSupported: true)];
        }

        try
        {
            return await SolutionReader.ReadProjectEntriesAsync(
                target.Path,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            IOException or
            InvalidOperationException or
            NotSupportedException)
        {
            throw new TargetSelectionException(
                $"Could not read solution '{target.Path}': {exception.Message}",
                exception);
        }
    }

    private static async Task<ProjectAnalysisResult> AnalyzeProjectAsync(
        string projectPath,
        Action<AnalysisProgress>? progress,
        int completedProjects,
        int totalProjects,
        CancellationToken ct)
    {
        EvaluatedProject project;

        try
        {
            project = ProjectEvaluator.Evaluate(projectPath);
        }
        catch (Exception exception) when (IsExpectedProjectException(exception))
        {
            return CreateUnavailableProject(
                projectPath,
                isSupported: true,
                $"Project evaluation failed: {exception.Message}");
        }

        progress?.Invoke(new AnalysisProgress(
            AnalysisProgressStage.ProjectEvaluated,
            projectPath,
            completedProjects,
            totalProjects));

        List<AnalysisDiagnostic> coordinatorDiagnostics = [];
        IReadOnlyList<DependencyGraph> graphs = ReadDependencyGraphs(
            project,
            coordinatorDiagnostics,
            ct);

        if (graphs.Count == 0)
        {
            foreach (EvaluatedTargetFramework framework in project.TargetFrameworks)
            {
                if (File.Exists(framework.AssetsFilePath))
                {
                    coordinatorDiagnostics.AddRange(
                        AssetsDiagnosticReader.Read(project.Path, framework));
                }
            }
            ProjectDependencyClassificationAnalysis unavailableClassification =
                CreateUnavailableClassification(project, ct);

            return new ProjectAnalysisResult(
                project.Path,
                IsSupported: true,
                AnalysisCompletion.Incomplete,
                unavailableClassification,
                OrderDiagnostics(coordinatorDiagnostics));
        }

        progress?.Invoke(new AnalysisProgress(
            AnalysisProgressStage.AssetsValidated,
            projectPath,
            completedProjects,
            totalProjects));

        ProjectUsageAnalysis assemblyUsage =
            await AssemblyUsageAnalyzer.AnalyzeAsync(project, ct)
                .ConfigureAwait(false);
        List<ReferenceResolutionAnalysis> references = [];

        foreach (EvaluatedTargetFramework framework in project.TargetFrameworks)
        {
            ct.ThrowIfCancellationRequested();
            references.Add(await ResolvedAssemblyReferenceReader.ReadAsync(
                project.Path,
                framework,
                ct).ConfigureAwait(false));
        }

        ProjectDependencyUsageAnalysis usage = DependencyUsageAnalyzer.Analyze(
            project,
            graphs,
            assemblyUsage,
            references,
            ct);
        ProjectDependencyClassificationAnalysis classification =
            DependencySafetyClassifier.Classify(
                project,
                graphs,
                usage,
                ignoredDeclarations: null,
                ct);

        progress?.Invoke(new AnalysisProgress(
            AnalysisProgressStage.UsageAnalyzed,
            projectPath,
            completedProjects,
            totalProjects));

        AnalysisDiagnostic[] diagnostics = OrderDiagnostics([
            .. coordinatorDiagnostics,
            .. classification.Diagnostics,
            .. assemblyUsage.Frameworks.SelectMany(framework =>
                framework.Diagnostics),
            .. references.SelectMany(reference => reference.Diagnostics),
            .. usage.Frameworks.SelectMany(framework => framework.Diagnostics)
        ]);

        bool complete = classification.Diagnostics.Count == 0 &&
                        assemblyUsage.Frameworks.Count ==
                            project.TargetFrameworks.Count &&
                        references.Count == project.TargetFrameworks.Count &&
                        usage.Frameworks.Count == project.TargetFrameworks.Count &&
                        assemblyUsage.Frameworks.All(framework =>
                            framework.Status == AnalysisStatus.Success) &&
                        references.All(reference =>
                            reference.Status == AnalysisStatus.Success) &&
                        usage.Frameworks.All(framework =>
                            framework.Status == AnalysisStatus.Success);

        return new ProjectAnalysisResult(
            project.Path,
            IsSupported: true,
            complete
                ? AnalysisCompletion.Complete
                : AnalysisCompletion.Incomplete,
            classification,
            diagnostics);
    }

    private static IReadOnlyList<DependencyGraph> ReadDependencyGraphs(
        EvaluatedProject project,
        List<AnalysisDiagnostic> diagnostics,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string[] assetsFiles = [.. project.TargetFrameworks
            .Select(framework => Path.GetFullPath(framework.AssetsFilePath))
            .Distinct(PathUtilities.Comparer)];

        if (assetsFiles.Length != 1)
        {
            diagnostics.Add(CreateCoordinatorDiagnostic(
                "DTA5001",
                AnalysisDiagnosticSeverity.Error,
                "The project evaluates to multiple assets files. This layout is not supported by the Alpha analyzer."));
            return [];
        }

        try
        {
            LockFile lockFile = AssetsFileReader.Read(assetsFiles[0]);
            AssetsFileValidator.Validate(lockFile, project);
            return DependencyGraphBuilder.Build(lockFile);
        }
        catch (FileNotFoundException exception) when (
            PathUtilities.Comparer.Equals(exception.FileName, assetsFiles[0]))
        {
            diagnostics.Add(CreateCoordinatorDiagnostic(
                "DTA5004",
                AnalysisDiagnosticSeverity.Error,
                $"Dependency assets file was not found: {assetsFiles[0]}. Run 'dotnet restore'."));
            return [];
        }
        catch (Exception exception) when (exception is
            IOException or
            InvalidDataException or
            FormatException or
            InvalidOperationException)
        {
            diagnostics.Add(CreateCoordinatorDiagnostic(
                "DTA5002",
                AnalysisDiagnosticSeverity.Error,
                $"Dependency assets could not be used: {exception.Message}"));
            return [];
        }
    }

    private static ProjectDependencyClassificationAnalysis
        CreateUnavailableClassification(
        EvaluatedProject project,
        CancellationToken ct)
    {
        ProjectDependencyUsageAnalysis usage = DependencyUsageAnalyzer.Analyze(
            project,
            graphs: [],
            new ProjectUsageAnalysis(project.Path, Frameworks: []),
            resolvedReferences: [],
            ct);

        return DependencySafetyClassifier.Classify(
            project,
            graphs: [],
            usage,
            ignoredDeclarations: null,
            ct);
    }

    private static ProjectAnalysisResult CreateUnavailableProject(
        string projectPath,
        bool isSupported,
        string message)
    {
        return new ProjectAnalysisResult(
            Path.GetFullPath(projectPath),
            isSupported,
            AnalysisCompletion.Failed,
            Classification: null,
            Diagnostics:
            [
                CreateCoordinatorDiagnostic(
                    "DTA5003",
                    AnalysisDiagnosticSeverity.Error,
                    message)
            ]);
    }

    private static bool IsExpectedProjectException(Exception exception)
    {
        return exception is
            IOException or
            UnauthorizedAccessException or
            InvalidDataException or
            InvalidProjectFileException or
            NotSupportedException or
            InvalidOperationException;
    }

    private static AnalysisDiagnostic CreateCoordinatorDiagnostic(
        string id,
        AnalysisDiagnosticSeverity severity,
        string message)
    {
        return new AnalysisDiagnostic(
            "Analysis",
            id,
            severity,
            message);
    }

    private static AnalysisDiagnostic[] OrderDiagnostics(
        IEnumerable<AnalysisDiagnostic> diagnostics)
    {
        return [.. diagnostics
            .Distinct()
            .OrderBy(diagnostic => diagnostic.Severity)
            .ThenBy(diagnostic => diagnostic.Source, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Id, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Message, StringComparer.Ordinal)];
    }
}

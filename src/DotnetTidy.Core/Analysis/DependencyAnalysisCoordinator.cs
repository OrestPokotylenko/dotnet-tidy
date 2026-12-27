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

        BuildContext[] requests = request.Contexts?.Distinct().ToArray() ?? [];
        IReadOnlyList<SolutionProjectEntry> entries =
            await GetProjectEntriesAsync(target, requests, ct).ConfigureAwait(false);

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

        var mappings = target.Type == TargetType.Solution
            ? requests.ToDictionary(pair => pair, pair => (IReadOnlyDictionary<string, ProjectMapping>)entries
                .GroupBy(item => item.Path, PathUtilities.Comparer)
                .ToDictionary(group => group.Key, group => group.Count() == 1
                    ? group.First().Mappings.Single(item => item.Requested == pair)
                    : ProjectMapping.Missing(group.Key, pair, "Ambiguous project mapping."), PathUtilities.Comparer))
            : null;

        if (mappings is { Count: > 0 } && analyzableEntries.Count > 0)
        {
            SolutionProperties.Resolve(target.Path, mappings, ct);
        }

        foreach (SolutionProjectEntry entry in analyzableEntries)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(new AnalysisProgress(
                AnalysisProgressStage.ProjectStarted,
                entry.Path,
                completedProjects,
                totalProjects));

            ProjectAnalysisResult result = requests.Length == 0
                ? await AnalyzeProjectAsync(entry.Path, progress, completedProjects, totalProjects, ct).ConfigureAwait(false)
                : await AnalyzeContextsAsync(entry.Path, requests, mappings, progress, completedProjects, totalProjects, ct)
                    .ConfigureAwait(false);

            results.Add(result);
            completedProjects++;
            progress?.Invoke(new AnalysisProgress(
                AnalysisProgressStage.ProjectCompleted,
                entry.Path,
                completedProjects,
                totalProjects));
        }

        if (requests.Length > 0)
        {
            for (int i = 0; i < results.Count; i++)
            {
                var result = results[i];
                if (result.Outcomes.Count == 0)
                {
                    results[i] = result with
                    {
                        Outcomes = [.. requests.Select(pair => new ContextOutcome(
                            mappings?[pair][result.ProjectPath] ?? ProjectMapping.Standalone(result.ProjectPath, pair),
                            result.IsSupported ? ContextStatus.Missing : ContextStatus.Unsupported,
                            result.Diagnostics[0].Message))]
                    };
                }
            }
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
            Requests = requests,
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
        BuildContext[] requests,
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
                requests, ct).ConfigureAwait(false);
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

    private static async Task<ProjectAnalysisResult> AnalyzeContextsAsync(
        string path,
        BuildContext[] requests,
        Dictionary<BuildContext, IReadOnlyDictionary<string, ProjectMapping>>? mappings,
        Action<AnalysisProgress>? progress,
        int completedProjects,
        int totalProjects,
        CancellationToken ct)
    {
        List<ProjectAnalysisResult> results = [];
        List<ContextOutcome> outcomes = [];
        foreach (var request in requests)
        {
            ct.ThrowIfCancellationRequested();
            var solution = mappings?[request];
            var mapping = solution?[path] ?? ProjectMapping.Standalone(path, request);
            if (mapping.Effective is null || mapping.Build is null)
            {
                outcomes.Add(new(mapping, ContextStatus.Missing, mapping.Problem));
                continue;
            }
            if (!mapping.Build.Value)
            {
                outcomes.Add(new(mapping, ContextStatus.Excluded, "Excluded from the solution build."));
                continue;
            }

            if (mapping.Selection is { } selection &&
                outcomes.FirstOrDefault(item => item.Mapping.Selection == selection) is { } equivalent)
            {
                outcomes.Add(equivalent.ForAlias(mapping));
                continue;
            }

            var verifier = new ContextVerifier(mapping, solution);
            try
            {
                var result = await AnalyzeProjectAsync(path, progress, completedProjects, totalProjects, ct,
                    mapping, verifier).ConfigureAwait(false);
                bool complete = result.Completion == AnalysisCompletion.Complete;
                var outcome = complete
                    ? ContextOutcome.Satisfied(mapping, verifier.Evidence ?? throw new InvalidDataException("Missing structural evidence."))
                    : new ContextOutcome(mapping, ContextStatus.Failed, result.Diagnostics.Count > 0 ? result.Diagnostics[0].Message : "Analysis incomplete.")
                    {
                        Evaluations = verifier.Evaluations
                    };
                results.Add(result with
                {
                    Classification = complete && result.Classification is { } analysis
                        ? DependencyDeclarationAggregator.Scope(analysis, mapping) : null
                });
                outcomes.Add(outcome);
            }
            catch (Exception exception) when (IsExpectedProjectException(exception))
            {
                var status = exception switch
                {
                    NotSupportedException => ContextStatus.Unsupported,
                    FileNotFoundException or DirectoryNotFoundException => ContextStatus.Missing,
                    _ => ContextStatus.Failed
                };
                string reason = status == ContextStatus.Missing
                    ? $"{exception.Message} Prepare matching restore artifacts for {mapping.Effective}."
                    : exception.Message;
                outcomes.Add(new(mapping, status, reason)
                {
                    Evaluations = verifier.Evaluations
                });
            }
        }

        var verified = outcomes.Where(item => item.Status == ContextStatus.Satisfied)
            .SelectMany(item => item.Evaluations);
        var classification = DependencyDeclarationAggregator.Combine(path,
            results.Select(item => item.Classification).OfType<ProjectDependencyClassificationAnalysis>(),
            verified, ct);
        var completion = outcomes.Any(item => item.Status == ContextStatus.Failed)
            ? AnalysisCompletion.Incomplete
            : results.Count > 0 ? DependencyAnalysisResult.CalculateCompletion(results)
            : outcomes.All(item => item.Status == ContextStatus.Excluded)
                ? AnalysisCompletion.Complete : AnalysisCompletion.Incomplete;
        return new ProjectAnalysisResult(path, true, completion, classification,
            OrderDiagnostics([.. results.SelectMany(item => item.Diagnostics)]))
        {
            Outcomes = outcomes
        };
    }

    private static async Task<ProjectAnalysisResult> AnalyzeProjectAsync(
        string projectPath,
        Action<AnalysisProgress>? progress,
        int completedProjects,
        int totalProjects,
        CancellationToken ct,
        ProjectMapping? mapping = null,
        ContextVerifier? verifier = null)
    {
        EvaluatedProject project;

        try
        {
            project = verifier is null ? ProjectEvaluator.Evaluate(projectPath, mapping?.Effective, ct) : verifier.Prepare(() => progress?.Invoke(new AnalysisProgress(
                AnalysisProgressStage.ArtifactsCaptured, projectPath, completedProjects, totalProjects)), ct);
        }
        catch (Exception exception) when (verifier is null && IsExpectedProjectException(exception))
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
            verifier, ct);

        if (graphs.Count == 0)
        {
            if (verifier is not null)
            {
                throw new InvalidDataException(coordinatorDiagnostics[0].Message);
            }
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

        if (verifier is not null)
        {
            await verifier.PrepareCompilationsAsync(project, ct).ConfigureAwait(false);
        }

        progress?.Invoke(new AnalysisProgress(
            AnalysisProgressStage.AssetsValidated,
            projectPath,
            completedProjects,
            totalProjects));

        ProjectUsageAnalysis assemblyUsage =
            await AssemblyUsageAnalyzer.AnalyzeAsync(project, verifier, ct)
                .ConfigureAwait(false);
        if (verifier is not null)
        {
            progress?.Invoke(new AnalysisProgress(AnalysisProgressStage.WorkspaceLoaded, projectPath, completedProjects, totalProjects));
            verifier.CheckStable(ct);
        }
        List<ReferenceResolutionAnalysis> references = [];

        foreach (EvaluatedTargetFramework framework in project.TargetFrameworks)
        {
            ct.ThrowIfCancellationRequested();
            references.Add(await ResolvedAssemblyReferenceReader.ReadAsync(
                project.Path,
                framework,
                ct).ConfigureAwait(false));
        }

        verifier?.VerifyReferences(references);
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

        if (complete && mapping is not null)
        {
            verifier?.Complete(project, mapping, ct);
        }
        else
        {
            verifier?.CheckStable(ct);
        }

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
        ContextVerifier? verifier, CancellationToken ct)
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
            if (verifier is not null)
            {
                return verifier.ReadRoot(project, assetsFiles[0], ct);
            }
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
            System.Xml.XmlException or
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

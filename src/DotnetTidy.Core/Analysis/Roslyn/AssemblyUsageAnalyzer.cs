using System.Collections.Concurrent;
using System.Globalization;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.Core.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace DotnetTidy.Core.Analysis.Roslyn;

internal static class AssemblyUsageAnalyzer
{
    public static Task<ProjectUsageAnalysis> AnalyzeAsync(
        EvaluatedProject evaluatedProject,
        CancellationToken ct = default) => AnalyzeAsync(evaluatedProject, null, ct);

    public static async Task<ProjectUsageAnalysis> AnalyzeAsync(
        EvaluatedProject evaluatedProject,
        ContextVerifier? verifier,
        CancellationToken ct)
    {
        MSBuildInitializer.EnsureInitialized();

        var frameworks = new FrameworkUsageAnalysis[
            evaluatedProject.TargetFrameworks.Count];

        for (int i = 0; i < evaluatedProject.TargetFrameworks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            frameworks[i] = await AnalyzeFrameworkAsync(
                evaluatedProject.Path,
                evaluatedProject.TargetFrameworks[i],
                verifier,
                ct).ConfigureAwait(false);
        }

        return new ProjectUsageAnalysis(
            evaluatedProject.Path,
            frameworks);
    }

    private static async Task<FrameworkUsageAnalysis> AnalyzeFrameworkAsync(
        string projectPath,
        EvaluatedTargetFramework framework,
        ContextVerifier? verifier,
        CancellationToken ct)
    {
        IReadOnlyList<AnalysisDiagnostic> assetsDiagnostics =
            AssetsDiagnosticReader.Read(projectPath, framework);
        using RoslynProjectLoadResult loadResult =
            await RoslynProjectLoader.LoadAsync(
                projectPath,
                framework,
                ct).ConfigureAwait(false);

        Project? loadedProject = loadResult.Project;

        if (loadedProject is null)
        {
            return CreateResult(
                framework,
                AnalysisStatus.Failed,
                assemblies: [],
                [.. assetsDiagnostics, .. loadResult.GetDiagnostics()],
                analyzerReferences: []);
        }

        Compilation? compilation;
        AnalyzerFileReference[] references = [.. loadedProject.AnalyzerReferences
            .OfType<AnalyzerFileReference>()];
        ConcurrentQueue<AnalysisDiagnostic> failures = new();
        HashSet<string> generators = new(PathUtilities.Comparer);

        void OnLoadFailure(object? sender, AnalyzerLoadFailureEventArgs args)
        {
            // A registered support library need not expose any extensions.
            if (args.ErrorCode != AnalyzerLoadFailureEventArgs.FailureErrorCode.NoAnalyzers)
            {
                failures.Enqueue(new AnalysisDiagnostic(
                    "Roslyn", "DTU2014", AnalysisDiagnosticSeverity.Warning,
                    $"Analyzer discovery failed for '{(sender as AnalyzerReference)?.FullPath}': {args.Message}"));
            }
        }

        foreach (AnalyzerFileReference reference in references)
        {
            reference.AnalyzerLoadFailed += OnLoadFailure;
        }

        try
        {
            compilation = await loadedProject.GetCompilationAsync(
                ct).ConfigureAwait(false);

            // The workspace already requested generators for this language to build
            // the compilation. GetAnalyzers would additionally instantiate analyzers.
            if (compilation is not null)
            {
                foreach (AnalyzerFileReference reference in references)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!reference.GetGenerators(loadedProject.Language).IsEmpty)
                    {
                        generators.Add(Path.GetFullPath(reference.FullPath));
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            List<AnalysisDiagnostic> diagnostics =
                [.. assetsDiagnostics, .. loadResult.GetDiagnostics(), CreateExceptionDiagnostic(exception)];

            return CreateResult(
                framework,
                AnalysisStatus.Failed,
                assemblies: [],
                diagnostics,
                GetAnalyzerPaths(loadedProject));
        }
        finally
        {
            foreach (AnalyzerFileReference reference in references)
            {
                reference.AnalyzerLoadFailed -= OnLoadFailure;
            }
        }

        if (compilation is null)
        {
            List<AnalysisDiagnostic> diagnostics =
            [
                .. loadResult.GetDiagnostics(),
                .. assetsDiagnostics,
                new AnalysisDiagnostic(
                    Source: "Roslyn",
                    Id: null,
                    Severity: AnalysisDiagnosticSeverity.Error,
                    Message: "Roslyn did not produce a compilation.")
            ];

            return CreateResult(
                framework,
                AnalysisStatus.Failed,
                assemblies: [],
                diagnostics,
                GetAnalyzerPaths(loadedProject));
        }

        try
        {
            FrameworkUsageAnalysis result = await AnalyzeCompilationAsync(
                framework,
                loadResult,
                loadedProject,
                compilation,
                [.. assetsDiagnostics, .. failures.Distinct().OrderBy(item => item.Message, StringComparer.Ordinal)],
                ct).ConfigureAwait(false);
            if (verifier is not null)
            {
                await verifier.CheckCompilationAsync(loadedProject, compilation, framework, loadResult.GetDiagnostics(), ct)
                    .ConfigureAwait(false);
            }
            return result with { SourceGeneratorPaths = generators };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            List<AnalysisDiagnostic> diagnostics =
                [.. assetsDiagnostics, .. loadResult.GetDiagnostics(), CreateExceptionDiagnostic(exception)];

            return CreateResult(
                framework,
                AnalysisStatus.Incomplete,
                assemblies: [],
                diagnostics);
        }
    }

    private static async Task<FrameworkUsageAnalysis> AnalyzeCompilationAsync(
        EvaluatedTargetFramework framework,
        RoslynProjectLoadResult loadResult,
        Project project,
        Compilation compilation,
        IReadOnlyList<AnalysisDiagnostic> assetsDiagnostics,
        CancellationToken ct)
    {
        List<AnalysisDiagnostic> diagnostics = [];

        (Dictionary<string, string> referencedProjectPaths,
            bool hasUnresolvedProjectReferences) =
            await GetReferencedProjectPathsAsync(
                project,
                diagnostics,
                ct).ConfigureAwait(false);

        diagnostics.AddRange(loadResult.GetDiagnostics());
        diagnostics.AddRange(assetsDiagnostics);

        return AnalyzeCompilation(
            framework,
            compilation,
            referencedProjectPaths,
            hasUnresolvedProjectReferences,
            diagnostics,
            GetAnalyzerPaths(project),
            ct);
    }

    internal static FrameworkUsageAnalysis AnalyzeCompilation(
        EvaluatedTargetFramework framework,
        Compilation compilation,
        Dictionary<string, string> referencedProjectPaths,
        bool hasUnresolvedProjectReferences,
        IReadOnlyList<AnalysisDiagnostic> knownDiagnostics,
        CancellationToken ct = default)
    {
        return AnalyzeCompilation(
            framework,
            compilation,
            referencedProjectPaths,
            hasUnresolvedProjectReferences,
            knownDiagnostics,
            analyzerReferences: [],
            ct: ct);
    }

    internal static FrameworkUsageAnalysis AnalyzeCompilation(
        EvaluatedTargetFramework framework,
        Compilation compilation,
        Dictionary<string, string> referencedProjectPaths,
        bool hasUnresolvedProjectReferences,
        IReadOnlyList<AnalysisDiagnostic> knownDiagnostics,
        IReadOnlyList<string> analyzerReferences,
        CancellationToken ct = default)
    {
        List<AnalysisDiagnostic> diagnostics = [.. knownDiagnostics];

        IEnumerable<Diagnostic> compilationDiagnostics =
            compilation.GetDiagnostics(ct)
                .Where(diagnostic =>
                    diagnostic.Severity is
                        DiagnosticSeverity.Warning or
                        DiagnosticSeverity.Error);

        diagnostics.AddRange(compilationDiagnostics.Select(
            diagnostic => ConvertCompilationDiagnostic(diagnostic, framework)));

        bool hasCompilationErrors = diagnostics.Any(diagnostic =>
            diagnostic.Source == "Compiler" &&
            diagnostic.Severity == AnalysisDiagnosticSeverity.Error);

        bool hasUnresolvedReferences = false;
        var references = new List<ReferenceEvidence>();

        foreach (MetadataReference reference in compilation.References)
        {
            if (reference.Properties.Kind != MetadataImageKind.Assembly)
            {
                continue;
            }

            IAssemblySymbol? assembly =
                compilation.GetAssemblyOrModuleSymbol(reference)
                    as IAssemblySymbol;

            if (assembly is null)
            {
                hasUnresolvedReferences = true;
                diagnostics.Add(new AnalysisDiagnostic(
                    Source: "Roslyn",
                    Id: null,
                    Severity: AnalysisDiagnosticSeverity.Error,
                    Message: $"Assembly reference '{reference.Display}' could not be resolved."));
                continue;
            }

            string identity = assembly.Identity.ToString();
            referencedProjectPaths.TryGetValue(
                identity,
                out string? referencedProjectPath);

            references.Add(new ReferenceEvidence(
                Reference: reference,
                Identity: identity,
                Name: assembly.Identity.Name,
                Version: assembly.Identity.Version?.ToString(),
                Path: GetReferencePath(reference),
                ReferencedProjectPath: referencedProjectPath));
        }

        bool hasWorkspaceDiagnostics = diagnostics.Any(diagnostic =>
            diagnostic.Source == "MSBuildWorkspace");
        bool hasUnreliableAssetsDiagnostics = diagnostics.Any(diagnostic =>
            diagnostic.Source == "NuGetAssets" &&
                diagnostic.Severity != AnalysisDiagnosticSeverity.Info ||
            (diagnostic.Source is "NuGetAudit" or "NuGetAuditAvailability") &&
                diagnostic.Severity == AnalysisDiagnosticSeverity.Error);
        bool isAuthoritative =
            !diagnostics.Any(diagnostic => diagnostic.Id == "DTU2014") &&
            !hasCompilationErrors &&
            !hasWorkspaceDiagnostics &&
            !hasUnreliableAssetsDiagnostics &&
            !hasUnresolvedReferences &&
            !hasUnresolvedProjectReferences;

        HashSet<MetadataReference> usedReferences = [];

        if (!hasCompilationErrors)
        {
            try
            {
                usedReferences.UnionWith(
                    compilation.GetUsedAssemblyReferences(ct));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                isAuthoritative = false;
                diagnostics.Add(CreateExceptionDiagnostic(exception));
            }
        }

        // Negative usage is only evidence when the entire framework analysis
        // remained authoritative. Incomplete results retain positives only.
        AssemblyUsage[] assemblies = [.. references
            .Select(reference => new AssemblyUsage(
                reference.Identity,
                reference.Name,
                reference.Version,
                reference.Path,
                reference.ReferencedProjectPath,
                usedReferences.Contains(reference.Reference)
                    ? true
                    : isAuthoritative
                        ? false
                        : null))
            .OrderBy(assembly => assembly.Identity, StringComparer.Ordinal)
            .ThenBy(assembly => assembly.Path, StringComparer.Ordinal)];

        IReadOnlyList<RuntimeUsageEvidence> runtimeUsage =
            RuntimeUsageAnalyzer.Analyze(compilation, ct);
        diagnostics.AddRange(runtimeUsage
            .Where(item => item.Name is null)
            .Select(item => new AnalysisDiagnostic(
                "RuntimeUsage",
                "DTU2013",
                AnalysisDiagnosticSeverity.Warning,
                item.Detail,
                TargetFramework: framework.TargetFramework,
                RuntimeIdentifier: framework.RuntimeIdentifier)));

        return CreateResult(
            framework,
            isAuthoritative
                ? AnalysisStatus.Success
                : AnalysisStatus.Incomplete,
            assemblies,
            diagnostics,
            analyzerReferences ?? [],
            runtimeUsage);
    }

    private static async Task<(Dictionary<string, string> Paths, bool Incomplete)>
        GetReferencedProjectPathsAsync(
            Project project,
            List<AnalysisDiagnostic> diagnostics,
            CancellationToken ct)
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        bool incomplete = false;

        foreach (Microsoft.CodeAnalysis.ProjectReference reference
                 in project.ProjectReferences)
        {
            Project? referencedProject =
                project.Solution.GetProject(reference.ProjectId);

            if (referencedProject?.FilePath is null)
            {
                incomplete = true;
                diagnostics.Add(new AnalysisDiagnostic(
                    Source: "Roslyn",
                    Id: null,
                    Severity: AnalysisDiagnosticSeverity.Error,
                    Message: $"Referenced project '{reference.ProjectId}' could not be resolved."));
                continue;
            }

            Compilation? compilation;

            try
            {
                compilation = await referencedProject.GetCompilationAsync(
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                incomplete = true;
                diagnostics.Add(CreateExceptionDiagnostic(exception));
                continue;
            }

            if (compilation is null)
            {
                incomplete = true;
                diagnostics.Add(new AnalysisDiagnostic(
                    Source: "Roslyn",
                    Id: null,
                    Severity: AnalysisDiagnosticSeverity.Error,
                    Message: $"Roslyn did not produce a compilation for referenced project '{referencedProject.FilePath}'."));
                continue;
            }

            string identity = compilation.Assembly.Identity.ToString();

            if (!paths.TryAdd(identity, referencedProject.FilePath))
            {
                incomplete = true;
                diagnostics.Add(new AnalysisDiagnostic(
                    Source: "Roslyn",
                    Id: null,
                    Severity: AnalysisDiagnosticSeverity.Error,
                    Message: $"Multiple project references produced assembly identity '{identity}'."));
            }
        }

        return (paths, incomplete);
    }

    private static string? GetReferencePath(MetadataReference reference)
    {
        return reference is PortableExecutableReference portableReference &&
               portableReference.FilePath is not null
            ? Path.GetFullPath(portableReference.FilePath)
            : null;
    }

    private static FrameworkUsageAnalysis CreateResult(
        EvaluatedTargetFramework framework,
        AnalysisStatus status,
        IReadOnlyList<AssemblyUsage> assemblies,
        IEnumerable<AnalysisDiagnostic> diagnostics,
        IReadOnlyList<string>? analyzerReferences = null,
        IReadOnlyList<RuntimeUsageEvidence>? runtimeUsage = null)
    {
        AnalysisDiagnostic[] orderedDiagnostics = [.. diagnostics
            .Distinct()
            .OrderBy(diagnostic => diagnostic.Severity)
            .ThenBy(diagnostic => diagnostic.Source, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Id, StringComparer.Ordinal)
            .ThenBy(diagnostic => diagnostic.Message, StringComparer.Ordinal)];

        return new FrameworkUsageAnalysis(
            framework.TargetFramework,
            framework.Configuration,
            framework.Platform,
            framework.RuntimeIdentifier,
            status,
            assemblies,
            orderedDiagnostics,
            analyzerReferences ?? [],
            runtimeUsage ?? []);
    }

    private static string[] GetAnalyzerPaths(Project project)
    {
        return [.. project.AnalyzerReferences
            .Select(reference => reference.FullPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path!))
            .Distinct(PathUtilities.Comparer)
            .OrderBy(path => path, StringComparer.Ordinal)];
    }

    private static AnalysisDiagnostic ConvertCompilationDiagnostic(
        Diagnostic diagnostic,
        EvaluatedTargetFramework framework)
    {
        bool warning = diagnostic.Severity == DiagnosticSeverity.Warning;
        return new AnalysisDiagnostic(
            Source: "Compiler",
            Id: diagnostic.Id,
            Severity: diagnostic.Severity == DiagnosticSeverity.Error
                ? AnalysisDiagnosticSeverity.Error
                : AnalysisDiagnosticSeverity.Warning,
            Message: diagnostic.GetMessage(CultureInfo.InvariantCulture),
            TargetFramework: warning ? framework.TargetFramework : null,
            RuntimeIdentifier: warning ? framework.RuntimeIdentifier : null,
            Location: GetDiagnosticLocation(diagnostic));
    }

    private static string? GetDiagnosticLocation(Diagnostic diagnostic)
    {
        if (diagnostic.Location == Location.None || !diagnostic.Location.IsInSource)
        {
            return null;
        }

        FileLinePositionSpan span = diagnostic.Location.GetLineSpan();
        return $"{span.Path}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1})";
    }

    private static AnalysisDiagnostic CreateExceptionDiagnostic(
        Exception exception)
    {
        return new AnalysisDiagnostic(
            Source: "Roslyn",
            Id: null,
            Severity: AnalysisDiagnosticSeverity.Error,
            Message: exception.Message);
    }

    private sealed record ReferenceEvidence(
        MetadataReference Reference,
        string Identity,
        string Name,
        string? Version,
        string? Path,
        string? ReferencedProjectPath);
}

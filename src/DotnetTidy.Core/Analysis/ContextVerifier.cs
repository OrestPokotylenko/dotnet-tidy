using System.Collections.Immutable;
using DotnetTidy.Core.Classification;
using DotnetTidy.Core.Dependencies;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Evaluation;
using DotnetTidy.Core.Evaluation;
using DotnetTidy.Core.IO;
using Microsoft.CodeAnalysis;

namespace DotnetTidy.Core.Analysis;

// One effective project evaluation. Do not retain compilations or workspaces between frameworks.
internal sealed class ContextVerifier(
    ProjectMapping mapping,
    IReadOnlyDictionary<string, ProjectMapping>? solution)
{
    private readonly string _projectPath = mapping.ProjectPath;
    private readonly BuildContext _effective = mapping.Effective ?? throw new InvalidDataException("Missing effective context.");
    private readonly RestoreEvidence _restore = new();
    private readonly Dictionary<(string Path, EvaluationContextIdentity Context), CompilerEvidence> _compiler = [];
    private readonly Dictionary<EvaluationContextIdentity, HashSet<string>> _references = [];
    private readonly Dictionary<string, EvaluatedProject> _children = new(PathUtilities.Comparer);
    private EvaluatedProject? _root;
    private (string Path, string Digest)? _snapshot;
    private Stage _stage;

    private enum Stage
    {
        New,
        Prepared,
        Restored,
        Compiling,
        Verified,
        Closed
    }

    // Consume the prerequisite before doing work. Exceptions and cancellation leave this attempt closed.
    private void Enter(Stage required)
    {
        var previous = _stage;
        _stage = Stage.Closed;
        if (previous != required)
        {
            throw new InvalidDataException($"Structural verification requires {required}, found {previous}.");
        }
    }

    public StructuralEvidence? Evidence
    {
        get; private set;
    }

    public IReadOnlyList<DependencyGraph> ReadRoot(EvaluatedProject project, string path, CancellationToken ct)
    {
        Enter(Stage.Prepared);
        ct.ThrowIfCancellationRequested();
        RequireRoot(project);
        var snapshot = AssetsFileReader.Read(path, true, out string digest);
        AssetsFileValidator.Validate(snapshot, project);
        if (!PathUtilities.Comparer.Equals(snapshot.PackageSpec?.RestoreMetadata?.ProjectPath, project.Path) ||
            project.TargetFrameworks.Any(item => !PathUtilities.Comparer.Equals(item.AssetsFilePath, path)))
        {
            throw new InvalidDataException("Restore snapshot does not match the evaluated project.");
        }
        var graphs = DependencyGraphBuilder.Build(snapshot);
        GeneratedRestoreImports.Validate(project, graphs, snapshot, ct);
        CheckGraphs(project, graphs, ct);
        _snapshot = (path, digest);
        _stage = Stage.Restored;
        return graphs;
    }

    private void RequireRoot(EvaluatedProject project)
    {
        if (!ReferenceEquals(project, _root))
        {
            throw new InvalidDataException("Evaluation does not belong to this verification scope.");
        }
    }

    public void Complete(EvaluatedProject root, ProjectMapping selected, CancellationToken ct)
    {
        Evidence = StructuralEvidence.Complete(this, root, selected, ct);
    }

    internal (string Path, string Digest, IReadOnlyList<EvaluationContextIdentity> Identities,
        IReadOnlyDictionary<string, string> Artifacts) Finish(EvaluatedProject root, ProjectMapping selected, CancellationToken ct)
    {
        Enter(Stage.Verified);
        ct.ThrowIfCancellationRequested();
        RequireRoot(root);
        if (!ReferenceEquals(mapping, selected) || _snapshot is not { } snapshot)
        {
            throw new InvalidDataException("Verification does not belong to this project mapping.");
        }

        var artifacts = _restore.Complete(snapshot.Path, snapshot.Digest, ct);
        return (snapshot.Path, snapshot.Digest,
            Evaluations.Select(id => id with { SolutionSelection = mapping.Selection }).ToImmutableArray(), artifacts);
    }

    public IReadOnlyList<EvaluationContextIdentity> Evaluations { get; private set; } = [];
    public string? Problem
    {
        get; private set;
    }

    public EvaluatedProject Prepare(Action captured, CancellationToken ct)
    {
        Enter(Stage.New);
        if (mapping.Build != true || mapping.Selection is not null && mapping.SolutionProperties is null ||
            (solution is null) != (mapping.Selection is null) ||
            solution is not null && !ReferenceEquals(solution[_projectPath], mapping))
        {
            throw new InvalidDataException("Missing reconciled project mapping.");
        }
        var globals = mapping.SolutionProperties;
        var pending = new Queue<string>();
        var discovery = new Dictionary<string, HashSet<string>>(PathUtilities.Comparer);
        pending.Enqueue(_projectPath);
        while (pending.TryDequeue(out string? path))
        {
            ct.ThrowIfCancellationRequested();
            if (discovery.ContainsKey(path))
            {
                continue;
            }

            var preliminary = ProjectEvaluator.Evaluate(path, _effective, ct, globals);
            discovery.Add(path, RestoreEvidence.Paths(preliminary));
            foreach (var edge in preliminary.TargetFrameworks.SelectMany(item => item.ProjectReferences))
            {
                if (edge.ContextMetadata is null && edge.ReferenceOutputAssembly &&
                    (solution is null || solution.TryGetValue(edge.Path, out var map) && map.Build == true && map.Effective == _effective))
                {
                    pending.Enqueue(edge.Path);
                }
            }
        }

        _restore.Begin(discovery.Values.SelectMany(paths => paths), ct);
        captured();
        foreach (var (path, paths) in discovery)
        {
            var project = Freeze(ProjectEvaluator.Evaluate(path, _effective, ct, globals));
            Capture(project, ct);
            if (!paths.SetEquals(RestoreEvidence.Paths(project)) ||
                project.TargetFrameworks.SelectMany(item => item.ProjectReferences).Any(edge => !discovery.ContainsKey(edge.Path)))
            {
                throw new InvalidDataException($"Restore or compilation inputs changed during analysis of '{path}'.");
            }
            _children.Add(path, project);
        }
        CheckStable(ct);
        var root = _children[_projectPath];
        _children.Remove(_projectPath);
        foreach (var project in _children.Values)
        {
            var snapshot = AssetsFileReader.Read(project.TargetFrameworks.Select(item => item.AssetsFilePath)
                .Distinct(PathUtilities.Comparer).Single());
            AssetsFileValidator.Validate(snapshot, project);
            var graphs = DependencyGraphBuilder.Build(snapshot);
            GeneratedRestoreImports.Validate(project, graphs, snapshot, ct);
            CheckGraphs(project, graphs, ct);
        }
        _root = root;
        _stage = Stage.Prepared;
        return root;
    }

    // Freeze the explicit evaluation before it leaves the verifier. Restore, compilation
    // and completion must all see the same framework, input and import identities.
    private static EvaluatedProject Freeze(EvaluatedProject project) => project with
    {
        TargetFrameworks = project.TargetFrameworks.Select(item => item with
        {
            ImportedFiles = (item.ImportedFiles ?? []).ToImmutableArray(),
            ProjectReferences = item.ProjectReferences.ToImmutableArray(),
            Inputs = item.Inputs is { } inputs ? inputs with
            {
                Sources = inputs.Sources.ToImmutableArray()
            } : null
        }).ToImmutableArray(),
        OuterBuild = project.OuterBuild is { } outer ? outer with
        {
            ImportedFiles = outer.ImportedFiles.ToImmutableArray()
        } : null
    };

    public async Task PrepareCompilationsAsync(EvaluatedProject root, CancellationToken ct)
    {
        Enter(Stage.Restored);
        RequireRoot(root);
        foreach (var project in _children.Values.Append(root))
        {
            foreach (var framework in project.TargetFrameworks)
            {
                var evidence = await CompilerEvidence.ReadAsync(project.Path, framework, ct).ConfigureAwait(false);
                _compiler.Add((project.Path, DependencySafetyClassifier.CreateContext(framework)), evidence);
            }
        }
        CheckStable(ct);
        _stage = Stage.Compiling;
    }

    private void Capture(EvaluatedProject project, CancellationToken ct)
    {
        if (project.Path == _projectPath)
        {
            Evaluations = project.TargetFrameworks.Select(DependencySafetyClassifier.CreateContext).ToImmutableArray();
        }

        if (project.TargetFrameworks.Count == 0 || project.TargetFrameworks.Select(DependencySafetyClassifier.CreateContext)
            .Distinct().Count() != project.TargetFrameworks.Count)
        {
            throw new NotSupportedException("Missing or duplicate target framework and RID evaluation.");
        }

        foreach (var framework in project.TargetFrameworks)
        {
            if (framework.ProjectReferences.Select(item => item.Path).Distinct(PathUtilities.Comparer).Count() != framework.ProjectReferences.Count)
            {
                throw new NotSupportedException($"Duplicate project references in '{project.Path}'.");
            }
            if (framework.Configuration != _effective.Configuration || framework.Platform != _effective.Platform ||
                framework.Inputs is null || framework.Inputs.SolutionProperties != mapping.SolutionProperties)
            {
                throw new NotSupportedException($"Evaluated context differs from {_effective} for '{project.Path}'.");
            }

            ct.ThrowIfCancellationRequested();
            string prefix = Path.Combine(framework.Inputs.ExtensionsDirectory, Path.GetFileName(project.Path));
            foreach (string import in new[] { prefix + ".nuget.g.props", prefix + ".nuget.g.targets" })
            {
                if (framework.ImportedFiles?.Contains(import, PathUtilities.Comparer) != true ||
                    project.OuterBuild?.ImportedFiles.Contains(import, PathUtilities.Comparer) == false)
                {
                    throw new NotSupportedException($"Restore import '{import}' is unavailable. Restore this context explicitly.");
                }
            }

            foreach (string file in (framework.ImportedFiles ?? []).Concat(project.OuterBuild?.ImportedFiles ?? []))
            {
                if ((file.EndsWith(".nuget.g.props", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".nuget.g.targets", StringComparison.OrdinalIgnoreCase)) &&
                    !PathUtilities.Comparer.Equals(file, prefix + ".nuget.g.props") &&
                    !PathUtilities.Comparer.Equals(file, prefix + ".nuget.g.targets"))
                {
                    throw new InvalidDataException($"Unexpected generated NuGet import '{file}'.");
                }
            }

            foreach (var edge in framework.ProjectReferences)
            {
                if (edge.ContextMetadata is not null || !edge.ReferenceOutputAssembly)
                {
                    throw new NotSupportedException($"Unsupported reference metadata {edge.ContextMetadata ?? "ReferenceOutputAssembly"} on '{edge.Path}'.");
                }

                if (solution is null)
                {
                    continue;
                }

                if (!solution.TryGetValue(edge.Path, out var childMapping))
                {
                    throw new NotSupportedException($"External reference '{edge.Path}' has no verified solution mapping.");
                }

                if (childMapping.Build != true || childMapping.Effective != _effective)
                {
                    throw new NotSupportedException($"Reference '{edge.Path}' is excluded, unmapped or requires a different context ({childMapping.Effective}).");
                }
            }
        }
    }

    public void CheckStable(CancellationToken ct)
    {
        var stage = _stage;
        _stage = Stage.Closed;
        _restore.CheckStable(ct);
        _stage = stage;
    }

    private static void CheckGraphs(EvaluatedProject project, IReadOnlyList<DependencyGraph> graphs, CancellationToken ct)
    {
        foreach (var evaluation in project.TargetFrameworks)
        {
            ct.ThrowIfCancellationRequested();
            var matches = graphs.Where(graph =>
                string.Equals(graph.TargetFramework, evaluation.TargetFramework, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(graph.RuntimeIdentifier, evaluation.RuntimeIdentifier, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
            {
                throw new InvalidDataException($"Restore graph missing or ambiguous for {evaluation.TargetFramework}/{evaluation.RuntimeIdentifier}. Restore this context.");
            }

            var graph = matches[0];
            CheckImports(graph, evaluation.ImportedFiles ?? [], false, ct);
            if (project.OuterBuild is { } outer)
            {
                CheckImports(graph, outer.ImportedFiles, true, ct);
            }
        }
    }

    private static void CheckImports(DependencyGraph graph, IReadOnlyList<string> imports, bool outer, CancellationToken ct)
    {
        // A generated import can survive a restore for a different configuration.
        var observed = imports.Where(path => graph.PackageFolders.Any(folder =>
            path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            .ToHashSet(PathUtilities.Comparer);
        foreach (var node in graph.Nodes.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (node.PackagePath is null)
            {
                continue;
            }

            var assets = outer ? node.Assets.BuildMultiTargeting : node.Assets.Build.Concat(node.Assets.BuildTransitive);
            foreach (string asset in assets)
            {
                if (!graph.PackageFolders.Any(folder => observed.Remove(PathUtilities.Normalize(
                    Path.Combine(node.PackagePath, asset), folder))))
                {
                    throw new InvalidDataException($"Cannot verify restore import '{asset}'. Restore the requested context.");
                }
            }
        }
        if (observed.Count != 0)
        {
            throw new InvalidDataException($"Unverified package import '{observed.First()}'. Check generated restore files.");
        }
    }

    public async Task CheckCompilationAsync(Project root, Compilation compilation, EvaluatedTargetFramework framework,
        IReadOnlyList<AnalysisDiagnostic> diagnostics, CancellationToken ct)
    {
        Enter(Stage.Compiling);
        try
        {
            if (!PathUtilities.Comparer.Equals(root.FilePath, _projectPath) ||
                _root?.TargetFrameworks.Any(item => ReferenceEquals(item, framework)) != true)
            {
                throw new NotSupportedException("Compilation does not belong to this evaluation.");
            }
            if (diagnostics.Count != 0)
            {
                throw new NotSupportedException($"Workspace diagnostic: {diagnostics[0].Message}");
            }

            var paths = await VerifyProjectAsync(root, compilation, framework, [], ct).ConfigureAwait(false);
            _references.Add(DependencySafetyClassifier.CreateContext(framework), paths);
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or
            IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Problem ??= exception.Message;
        }
        _stage = Stage.Compiling;
    }

    private async Task<HashSet<string>> VerifyProjectAsync(Project project, Compilation compilation,
        EvaluatedTargetFramework framework, HashSet<(ProjectId, EvaluationContextIdentity)> visited, CancellationToken ct, int depth = 0)
    {
        if (depth > 128)
        {
            throw new NotSupportedException("Project reference verification exceeded 128 nested edges.");
        }
        string path = project.FilePath ?? throw new NotSupportedException("Missing workspace project path.");
        var identity = DependencySafetyClassifier.CreateContext(framework);
        if (!_compiler.TryGetValue((path, identity), out var evidence))
        {
            throw new NotSupportedException($"No SDK compiler evidence for '{path}'.");
        }
        evidence.Check(path, framework, project, compilation, ct);
        var paths = new HashSet<string>(PathUtilities.Comparer);
        foreach (var reference in compilation.References)
        {
            if (reference.Properties.EmbedInteropTypes || !reference.Properties.Aliases.IsDefaultOrEmpty ||
                reference is PortableExecutableReference pe && (pe.FilePath is null || !paths.Add(pe.FilePath)))
            {
                throw new NotSupportedException($"Unverified reference aliases, embedded interop or duplicate references for '{path}'.");
            }
        }

        // Every direct edge is required. The SDK may additionally pass any reachable
        // transitive projects to the compiler. Resolution must corroborate each output.
        var direct = framework.ProjectReferences.Select(item => item.Path).ToHashSet(PathUtilities.Comparer);
        var reachable = new Dictionary<string, EvaluatedTargetFramework>(PathUtilities.Comparer);
        var pending = new Queue<string>(direct);
        while (pending.TryDequeue(out string? next))
        {
            ct.ThrowIfCancellationRequested();
            if (reachable.ContainsKey(next))
            {
                continue;
            }
            if (!_children.TryGetValue(next, out var child))
            {
                throw new NotSupportedException($"Undiscovered or cyclic project reference '{next}'.");
            }
            var matches = child.TargetFrameworks.Where(item => DependencySafetyClassifier.CreateContext(item) == identity).ToArray();
            if (matches.Length != 1)
            {
                throw new NotSupportedException($"Unverified target framework or RID for '{next}'.");
            }
            reachable.Add(next, matches[0]);
            foreach (var edge in matches[0].ProjectReferences)
            {
                pending.Enqueue(edge.Path);
            }
        }

        var compilerReferences = compilation.References.OfType<CompilationReference>().ToList();
        foreach (var reference in project.ProjectReferences)
        {
            ct.ThrowIfCancellationRequested();
            var child = project.Solution.GetProject(reference.ProjectId);
            if (child?.FilePath is not { } file || !reachable.Remove(file, out var target) ||
                child.OutputFilePath is null || !PathUtilities.Comparer.Equals(child.OutputFilePath, target.TargetPath) ||
                !paths.Add(child.OutputFilePath))
            {
                throw new NotSupportedException($"Unmatched Roslyn project reference in '{path}'.");
            }

            direct.Remove(file);
            var childCompilation = await child.GetCompilationAsync(ct).ConfigureAwait(false);
            if (childCompilation is null || compilerReferences.RemoveAll(item => item.Compilation == childCompilation) != 1)
            {
                throw new NotSupportedException($"Unverified referenced compilation for '{file}'.");
            }
            if (visited.Add((child.Id, identity)))
            {
                if (childCompilation.GetDiagnostics(ct).Any(d => d.Severity == DiagnosticSeverity.Error))
                {
                    throw new NotSupportedException($"Referenced compilation failed for '{file}'.");
                }
                var childPaths = await VerifyProjectAsync(child, childCompilation, target, visited, ct, depth + 1).ConfigureAwait(false);
                var resolved = await ResolvedAssemblyReferenceReader.ReadAsync(file, target, ct).ConfigureAwait(false);
                CheckReferences(childPaths, resolved);
            }
        }
        if (direct.Count != 0 || compilerReferences.Count != 0)
        {
            throw new NotSupportedException($"Missing or extra compilation references for '{path}'.");
        }
        return paths;
    }

    public void VerifyReferences(IReadOnlyList<ReferenceResolutionAnalysis> references)
    {
        Enter(Stage.Compiling);
        if (Problem is not null || _references.Count != Evaluations.Count || references.Count != Evaluations.Count)
        {
            throw new NotSupportedException(Problem ?? "Compilation evidence unavailable for the requested context.");
        }

        for (int i = 0; i < references.Count; i++)
        {
            var reference = references[i];
            if (Evaluations[i] != new EvaluationContextIdentity(reference.TargetFramework, reference.Configuration,
                reference.Platform, reference.RuntimeIdentifier))
            {
                throw new NotSupportedException("Reference resolution context differs from evaluation.");
            }
            CheckReferences(_references[Evaluations[i]], reference);
        }
        _stage = Stage.Verified;
    }

    private static void CheckReferences(HashSet<string> paths, ReferenceResolutionAnalysis resolution)
    {
        if (resolution.Status != AnalysisStatus.Success ||
            !paths.SetEquals(resolution.References.Select(item => item.Path)))
        {
            throw new NotSupportedException("Resolved assembly or project outputs differ from the compilation.");
        }
    }
}

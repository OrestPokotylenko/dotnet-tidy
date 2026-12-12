using System.Collections.Concurrent;
using DotnetTidy.Core.Domain.Analysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace DotnetTidy.Core.Analysis.Roslyn;

internal sealed class RoslynProjectLoadResult : IDisposable
{
    private readonly ConcurrentQueue<AnalysisDiagnostic> _diagnostics;
    private readonly MSBuildWorkspace? _workspace;

    public RoslynProjectLoadResult(
        MSBuildWorkspace? workspace,
        Project? project,
        ConcurrentQueue<AnalysisDiagnostic> diagnostics)
    {
        _workspace = workspace;
        Project = project;
        _diagnostics = diagnostics;
    }

    public Project? Project
    {
        get;
    }

    public IReadOnlyList<AnalysisDiagnostic> GetDiagnostics()
    {
        return [.. _diagnostics];
    }

    public void Dispose()
    {
        _workspace?.Dispose();
    }
}

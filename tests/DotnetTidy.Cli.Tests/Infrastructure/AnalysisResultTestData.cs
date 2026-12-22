using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;

namespace DotnetTidy.Cli.Tests.Infrastructure;

internal static class AnalysisResultTestData
{
    internal static ProjectAnalysisResult CreateProjectResult(
        string projectPath,
        AnalysisCompletion completion,
        DependencyClassification? classification)
    {
        ProjectDependencyClassificationAnalysis analysis = classification is null
            ? new ProjectDependencyClassificationAnalysis(
                projectPath,
                Contexts: [],
                Declarations: [])
            : CreateClassification(projectPath, classification.Value);

        return new ProjectAnalysisResult(
            projectPath,
            IsSupported: true,
            completion,
            analysis,
            Diagnostics: []);
    }

    internal static ProjectDependencyClassificationAnalysis CreateClassification(
        string projectPath,
        DependencyClassification classification)
    {
        var context = new EvaluationContextIdentity(
            "net10.0",
            "Debug",
            "AnyCPU",
            RuntimeIdentifier: null);
        var identity = new DependencyDeclarationIdentity(
            DependencyType.Package,
            "EXAMPLE.PACKAGE",
            projectPath,
            projectPath,
            SourceLine: 10,
            SourceColumn: 5,
            "Example.Package",
            Occurrence: 0,
            IsReliable: true);
        DependencyClassificationReason[] reasons =
        [
            new DependencyClassificationReason(
                DependencyClassificationReasonCode.NoStaticSafeRemovalPolicy,
                DependencyClassificationReasonKind.Blocking,
                "Static evidence does not establish removal safety.",
                Evidence: [])
        ];
        var contextResult = new ContextDependencyClassification(
            context,
            "Example.Package",
            "1.0.0",
            DependencyType.Package,
            IsDirectDependency: true,
            identity,
            DependencyPresence.Present,
            classification,
            IsModificationAllowed: true,
            reasons);
        var declaration = new DependencyDeclarationClassification(
            identity,
            "Example.Package",
            classification,
            IsModificationAllowed: true,
            [contextResult],
            reasons);

        return new ProjectDependencyClassificationAnalysis(
            projectPath,
            [contextResult],
            [declaration]);
    }

    internal static ProjectAnalysisResult CreateGraphFailureProject(string path)
    {
        ProjectAnalysisResult project = CreateProjectResult(
            path,
            AnalysisCompletion.Incomplete,
            DependencyClassification.Unknown);
        DependencyDeclarationClassification declaration = Assert.Single(project.Classification!.Declarations);
        var missingGraph = new DependencyClassificationReason(
            DependencyClassificationReasonCode.MissingDependencyGraph,
            DependencyClassificationReasonKind.Blocking,
            "No restored dependency graph matches the evaluation context.",
            Evidence: []);
        ContextDependencyClassification context = Assert.Single(declaration.Contexts) with
        {
            Reasons = [missingGraph]
        };
        declaration = declaration with { Contexts = [context], Reasons = [missingGraph] };
        return project with
        {
            Classification = project.Classification with
            {
                Contexts = [context],
                Declarations = [declaration]
            },
            Diagnostics =
            [
                new AnalysisDiagnostic(
                    "Analysis",
                    "DTA5002",
                    AnalysisDiagnosticSeverity.Error,
                    "Dependency assets could not be used. Run 'dotnet restore'.")
            ]
        };
    }
}

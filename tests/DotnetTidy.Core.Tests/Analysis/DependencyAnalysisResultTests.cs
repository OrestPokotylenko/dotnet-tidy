using DotnetTidy.Core.Domain.Analysis;

namespace DotnetTidy.Core.Tests.Analysis;

public sealed class DependencyAnalysisResultTests
{
    [Fact]
    public void CalculateCompletion_WithCompleteProject_ReturnsComplete()
    {
        var project = new ProjectAnalysisResult(
            "App.csproj",
            IsSupported: true,
            AnalysisCompletion.Complete,
            Classification: null,
            Diagnostics: []);

        AnalysisCompletion completion =
            DependencyAnalysisResult.CalculateCompletion([project]);

        Assert.Equal(AnalysisCompletion.Complete, completion);
    }

    [Fact]
    public void CalculateCompletion_WithCompleteAndFailedProjects_ReturnsIncomplete()
    {
        ProjectAnalysisResult[] projects =
        [
            new ProjectAnalysisResult(
                "App.csproj",
                IsSupported: true,
                AnalysisCompletion.Complete,
                Classification: null,
                Diagnostics: []),
            new ProjectAnalysisResult(
                "Missing.csproj",
                IsSupported: true,
                AnalysisCompletion.Failed,
                Classification: null,
                Diagnostics: [])
        ];

        AnalysisCompletion completion =
            DependencyAnalysisResult.CalculateCompletion(projects);

        Assert.Equal(AnalysisCompletion.Incomplete, completion);
    }

    [Fact]
    public void CalculateCompletion_WithOnlyFailedProjects_ReturnsFailed()
    {
        var project = new ProjectAnalysisResult(
            "Unsupported.vbproj",
            IsSupported: false,
            AnalysisCompletion.Failed,
            Classification: null,
            Diagnostics: []);

        AnalysisCompletion completion =
            DependencyAnalysisResult.CalculateCompletion([project]);

        Assert.Equal(AnalysisCompletion.Failed, completion);
    }
}

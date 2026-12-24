using System.Xml.Linq;
using DotnetTidy.Core.Analysis;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.IntegrationTests.Infrastructure;
using static DotnetTidy.IntegrationTests.Classification.ClassificationTestProjects;

namespace DotnetTidy.IntegrationTests.Exclusions;

[Collection(MSBuildIntegrationCollectionDefinition.Name)]
public sealed class TidyIgnoreIntegrationTests
{
    [Fact]
    public async Task TargetPolicy_PreservesCentrallyManagedMultiTargetAnalysisAndTransitiveEvidence()
    {
        using TemporaryDotnetWorkspace workspace = new();
        CancellationToken ct = TestContext.Current.CancellationToken;
        PackTool(workspace, "Company.Child");
        PackTool(workspace, "Company.Parent", child: "Company.Child");
        TemporaryProject app = TemporaryProject.Create(workspace.RootPath, "App", XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;netstandard2.1</TargetFrameworks>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Company.Parent" />
              </ItemGroup>
            </Project>
            """), new Dictionary<string, string> { ["Value.cs"] = "#warning Keep this diagnostic\npublic class Value { }" });
        await File.WriteAllTextAsync(Path.Combine(app.DirectoryPath, "Directory.Packages.props"), """
            <Project>
              <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
              <ItemGroup><PackageVersion Include="Company.Parent" Version="1.0.0" /></ItemGroup>
            </Project>
            """, ct);
        string root = Directory.CreateDirectory(Path.Combine(workspace.RootPath, "Solution")).FullName;
        string solution = Path.Combine(root, "Example.slnx");
        TemporarySolution.Write(solution, app.ProjectPath);
        await workspace.RestoreSuccessfullyAsync(app);

        var request = new DependencyAnalysisRequest(workspace.RootPath,
            SolutionPath: Path.GetRelativePath(workspace.RootPath, solution));
        var baseline = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        Assert.Null(baseline.Exclusions.SourcePath);
        Assert.Equal(AnalysisCompletion.Complete, baseline.Completion);
        var project = Assert.Single(baseline.Projects);
        Assert.Contains(project.Diagnostics, item => item.Id == "CS1030");
        var declaration = Assert.Single(project.Classification!.Declarations);
        Assert.Equal(2, declaration.Contexts.Count);
        Assert.NotEmpty(declaration.Reasons);
        Assert.Contains(project.Classification.Contexts, item =>
            item.Id == "Company.Child" && item.DeclarationIdentity is null);

        await File.WriteAllTextAsync(Path.Combine(workspace.RootPath, ".tidyignore"), "!", ct);
        await File.WriteAllTextAsync(Path.Combine(app.DirectoryPath, ".tidyignore"), "!Company.*", ct);
        await File.WriteAllTextAsync(Path.Combine(root, ".tidyignore"), "Company.*", ct);
        var excluded = await DependencyAnalysisCoordinator.AnalyzeAsync(request, ct: ct);
        Assert.Equal(baseline.Completion, excluded.Completion);
        Assert.Equivalent(baseline.Diagnostics, excluded.Diagnostics, strict: true);
        Assert.Equivalent(baseline.Projects, excluded.Projects, strict: true);
        Assert.True(excluded.Exclusions.Matches["company.child"].IsExclusion);
        Assert.True(excluded.Exclusions.Match(declaration)?.IsExclusion);
        Assert.Equal(2, excluded.Exclusions.Matches.Count);

        var standalone = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new DependencyAnalysisRequest(app.DirectoryPath), ct: ct);
        Assert.False(standalone.Exclusions.Match(declaration)?.IsExclusion);
    }

    [Fact]
    public async Task InvalidPolicy_PreservesMissingRestoreDiagnostics()
    {
        using TemporaryDotnetWorkspace workspace = new();
        CancellationToken ct = TestContext.Current.CancellationToken;
        TemporaryProject app = TemporaryProject.CreateWithSource(workspace, "App", "class App { }");
        await File.WriteAllTextAsync(Path.Combine(app.DirectoryPath, ".tidyignore"), "*\n!", ct);
        var result = await DependencyAnalysisCoordinator.AnalyzeAsync(
            new DependencyAnalysisRequest(workspace.RootPath, ProjectPath: app.ProjectPath), ct: ct);
        Assert.False(result.Exclusions.IsValid);
        Assert.Equal("DTA6001", Assert.Single(result.Diagnostics).Id);
        Assert.NotEqual(AnalysisCompletion.Complete, result.Completion);
        Assert.Contains(Assert.Single(result.Projects).Diagnostics, item => item.Id == "DTA5004");
    }
}

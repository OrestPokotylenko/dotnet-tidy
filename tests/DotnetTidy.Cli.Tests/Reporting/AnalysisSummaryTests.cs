using DotnetTidy.Cli.Reporting;
using DotnetTidy.Cli.Tests.Infrastructure;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Discovery;
using static DotnetTidy.Cli.Tests.Infrastructure.AnalysisResultTestData;

namespace DotnetTidy.Cli.Tests.Reporting;

public sealed class AnalysisSummaryTests
{
    [Fact]
    public async Task InvokeAsync_WithoutOptions_PrintsAnalysisSummary()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(
            AnalysisCompletion.Complete);

        CommandResult result = await invocation.InvokeAsync(analysis);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains($"DotnetTidy {AnalysisReporter.GetVersion()}", result.Output);
        Assert.Contains("App.csproj - 1 project", result.Output);
        Assert.Contains("Used", result.Output);
        Assert.Contains("Possibly unused", result.Output);
        Assert.Contains("Unknown", result.Output);
        Assert.Contains("No dependency files modified.", result.Output);
        Assert.Empty(result.Error);
        Assert.DoesNotContain("\u001b[", result.Output);
        Assert.DoesNotContain("Ignored", result.Output);
        Assert.DoesNotContain("Safe to remove", result.Output);
        Assert.True(result.Output.IndexOf($"DotnetTidy {AnalysisReporter.GetVersion()}", StringComparison.Ordinal) <
            result.Output.IndexOf("App.csproj - 1 project", StringComparison.Ordinal));
        Assert.True(result.Output.IndexOf("App.csproj - 1 project", StringComparison.Ordinal) <
            result.Output.IndexOf("Summary", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvokeAsync_ReportUsesFullPackageVersion()
    {
        using TidyCommandTestContext invocation = new();
        CommandResult report = await invocation.InvokeAsync(invocation.CreateResult(AnalysisCompletion.Complete));

        string expectedVersion = ThisAssembly.NuGetPackageVersion;
        Assert.False(string.IsNullOrWhiteSpace(expectedVersion));
        Assert.Equal(expectedVersion, AnalysisReporter.GetVersion());
        Assert.StartsWith($"DotnetTidy {expectedVersion}{Environment.NewLine}", report.Output);
    }

    [Fact]
    public void ProjectStyle_UsesSymbolsForTerminalCapability()
    {
        Assert.Equal("✓", AnalysisReporter.ProjectStyle(AnalysisCompletion.Complete, unicode: true).Symbol);
        Assert.Equal("✗", AnalysisReporter.ProjectStyle(AnalysisCompletion.Failed, unicode: true).Symbol);
        Assert.Equal("+", AnalysisReporter.ProjectStyle(AnalysisCompletion.Complete, unicode: false).Symbol);
        Assert.Equal("x", AnalysisReporter.ProjectStyle(AnalysisCompletion.Failed, unicode: false).Symbol);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 4)]
    [InlineData(8, 9)]
    public void ProgressPosition_UsesOneBasedCurrentProjectNumber(
        int completedProjects,
        int expectedPosition)
    {
        var progress = new AnalysisProgress(
            AnalysisProgressStage.ProjectStarted,
            "Application.csproj",
            completedProjects,
            TotalProjects: 9);

        Assert.Equal(expectedPosition, ProgressReporter.GetCurrentProjectPosition(progress));
    }

    [Fact]
    public void ProgressLine_UsesCurrentProjectWording()
    {
        Assert.Equal(
            "Analyzing project 1/9: Application",
            ProgressReporter.FormatProgressLine(1, 9, "Application"));
    }

    [Fact]
    public async Task InvokeAsync_WithCollidingProjectNames_DisplaysRelativePaths()
    {
        using TidyCommandTestContext invocation = new();
        string first = Path.Combine(invocation.WorkingDirectory, "src", "App.csproj");
        string second = Path.Combine(invocation.WorkingDirectory, "tests", "App.csproj");
        var target = new ResolvedTarget(
            Path.Combine(invocation.WorkingDirectory, "Mixed.slnx"),
            TargetType.Solution);
        var analysis = new DependencyAnalysisResult(
            target,
            MSBuildInstance: null,
            AnalysisCompletion.Complete,
            [
                CreateProjectResult(first, AnalysisCompletion.Complete, null),
                CreateProjectResult(second, AnalysisCompletion.Complete, null)
            ],
            Diagnostics: []);

        CommandResult result = await invocation.InvokeAsync(analysis);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(Path.Combine("src", "App.csproj"), result.Output);
        Assert.Contains(Path.Combine("tests", "App.csproj"), result.Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_WithProjectReferences_FormatsDependencyPathsFromWorkingDirectory(bool verbose)
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(
            AnalysisCompletion.Complete,
            DependencyClassification.PossiblyUnused);
        ProjectAnalysisResult project = Assert.Single(analysis.Projects);
        DependencyDeclarationClassification package = Assert.Single(project.Classification!.Declarations);

        string first = Path.Combine("src", "My[Lib].csproj");
        string second = Path.Combine("tests", "My[Lib].csproj");
        string external = Path.GetFullPath(Path.Combine(invocation.WorkingDirectory, "..", "Shared.csproj"));
        string relative = Path.Combine("..", "Relative.csproj");
        List<(string Id, string Display)> references =
        [
            (Path.Combine(invocation.WorkingDirectory, first), first),
            (Path.Combine(invocation.WorkingDirectory, second), second),
            (external, external),
            (relative, relative)
        ];
        if (OperatingSystem.IsWindows())
        {
            string other = invocation.WorkingDirectory.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase)
                ? @"D:\Other.csproj"
                : @"C:\Other.csproj";
            references.Add((other, other));
        }

        List<DependencyDeclarationClassification> declarations = [package];
        foreach (var reference in references)
        {
            declarations.Add(package with
            {
                Id = reference.Id,
                Identity = package.Identity with
                {
                    Type = DependencyType.Project,
                    CanonicalDependencyId = reference.Id.ToUpperInvariant()
                }
            });
        }
        project = project with
        {
            Classification = project.Classification with
            {
                Declarations = declarations
            }
        };
        CommandResult result = await invocation.InvokeAsync(
            analysis with
            {
                Projects = [project]
            },
            verbose ? "--verbose" : "--check");

        Assert.Equal(0, result.ExitCode);
        string suffix = verbose ? "" : " 1.0.0";
        Assert.Contains("Possibly unused Example.Package 1.0.0", result.Output);
        foreach (var reference in references)
        {
            Assert.Contains($"Possibly unused {reference.Display}{suffix}{Environment.NewLine}", result.Output);
        }

        if (verbose)
        {
            Assert.Contains("Declared at: App.csproj:10", result.Output);
        }
    }

    [Fact]
    public async Task InvokeAsync_WithVerboseDetails_DisplaysRelativeAndOriginalCasePaths()
    {
        using TidyCommandTestContext invocation = new();
        string sourcePath = Path.Combine(invocation.WorkingDirectory, "SRC", "APP.csproj");
        string originalCaseSourcePath = Path.Combine(invocation.WorkingDirectory, "src", "App.csproj");
        ProjectAnalysisResult project = CreateProjectResult(
            sourcePath,
            AnalysisCompletion.Complete,
            DependencyClassification.PossiblyUnused);
        DependencyDeclarationClassification declaration =
            Assert.Single(project.Classification!.Declarations);
        declaration = declaration with
        {
            SourceFilePath = originalCaseSourcePath,
            Reasons =
            [
                new DependencyClassificationReason(
                    DependencyClassificationReasonCode.NoStaticSafeRemovalPolicy,
                    DependencyClassificationReasonKind.Blocking,
                    "Static evidence does not establish removal safety.",
                    [new DependencyClassificationEvidence(
                        "Asset",
                        Path.Combine(invocation.WorkingDirectory, "SRC", "Assets", "Library.dll")),
                     new DependencyClassificationEvidence(
                         "Asset",
                         "bin/placeholder/App.dll")])
            ]
        };
        project = project with
        {
            Classification = project.Classification with
            {
                Declarations = [declaration]
            }
        };

        CommandResult result = await invocation.InvokeAsync(
            new DependencyAnalysisResult(
                new ResolvedTarget(sourcePath, TargetType.Project),
                MSBuildInstance: null,
                AnalysisCompletion.Complete,
                [project],
                Diagnostics: []),
            "--verbose");

        Assert.Contains($"src{Path.DirectorySeparatorChar}App.csproj:10", result.Output);
        Assert.Contains(
            Path.Combine("SRC", "Assets", "Library.dll"),
            result.Output);
        Assert.Contains("bin/placeholder/App.dll", result.Output);
        Assert.DoesNotContain(invocation.WorkingDirectory, result.Output);
    }
}

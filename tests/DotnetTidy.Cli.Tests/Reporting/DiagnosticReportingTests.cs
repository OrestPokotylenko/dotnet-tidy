using DotnetTidy.Cli.Tests.Infrastructure;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Discovery;
using static DotnetTidy.Cli.Tests.Infrastructure.AnalysisResultTestData;

namespace DotnetTidy.Cli.Tests.Reporting;

public sealed class DiagnosticReportingTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task InvokeAsync_WhenAllAssetsMissing_ShowsFocusedRestoreMessage(int projectCount)
    {
        using TidyCommandTestContext invocation = new();
        ProjectAnalysisResult[] projects = [.. Enumerable.Range(1, projectCount)
            .Select(index => CreateGraphFailureProject(Path.Combine(invocation.WorkingDirectory, $"App{index}.csproj")) with
            {
                Diagnostics = [new AnalysisDiagnostic("Analysis", "DTA5004",
                    AnalysisDiagnosticSeverity.Error, "Dependency assets file was not found. Run 'dotnet restore'.")]
            })];
        string targetPath = projectCount == 1 ? projects[0].ProjectPath :
            Path.Combine(invocation.WorkingDirectory, "AllMissing.slnx");
        var result = new DependencyAnalysisResult(
            new ResolvedTarget(targetPath, projectCount == 1 ? TargetType.Project : TargetType.Solution),
            MSBuildInstance: null, AnalysisCompletion.Incomplete, projects, Diagnostics: []);

        CommandResult normal = await invocation.InvokeAsync(result);
        CommandResult verbose = await invocation.InvokeAsync(result, "--verbose");

        Assert.Equal(3, normal.ExitCode);
        Assert.Contains("Dependency restore required", normal.Output);
        Assert.Contains($"missing for all {projectCount} project", normal.Output);
        Assert.Contains($"0/{projectCount} projects complete", normal.Output);
        Assert.Matches($@"Unknown\s+{projectCount}", normal.Output);
        Assert.DoesNotContain("DTA5004", normal.Output);
        Assert.DoesNotContain("  Incomplete", normal.Output);
        Assert.DoesNotContain("\u001b[", normal.Output);
        Assert.Contains("DTA5004", verbose.Output);
        Assert.Contains("Incomplete", verbose.Output);
        Assert.Equal(3, verbose.ExitCode);
    }

    [Fact]
    public async Task InvokeAsync_WithPartialMissingAssets_PreservesSuccessfulProject()
    {
        using TidyCommandTestContext invocation = new();
        ProjectAnalysisResult affected = CreateGraphFailureProject(
            Path.Combine(invocation.WorkingDirectory, "Missing.csproj")) with
        {
            Diagnostics = [new AnalysisDiagnostic("Analysis", "DTA5004",
                AnalysisDiagnosticSeverity.Error, "Dependency assets file was not found. Run 'dotnet restore'.")]
        };
        ProjectAnalysisResult complete = CreateProjectResult(
            Path.Combine(invocation.WorkingDirectory, "Complete.csproj"),
            AnalysisCompletion.Complete, DependencyClassification.Used);
        var result = new DependencyAnalysisResult(
            new ResolvedTarget(Path.Combine(invocation.WorkingDirectory, "Mixed.slnx"), TargetType.Solution),
            MSBuildInstance: null, AnalysisCompletion.Incomplete,
            [affected, complete], Diagnostics: []);

        CommandResult report = await invocation.InvokeAsync(result);

        Assert.Equal(3, report.ExitCode);
        Assert.Contains("missing for 1 of 2 projects", report.Output);
        Assert.Contains("Complete", report.Output);
        Assert.Matches(@"Used\s+1", report.Output);
        Assert.Matches(@"Unknown\s+1", report.Output);
        Assert.DoesNotContain("DTA5004", report.Output);
    }

    [Theory]
    [InlineData((int)AnalysisDiagnosticSeverity.Error, "Errors")]
    [InlineData((int)AnalysisDiagnosticSeverity.Warning, "Warnings")]
    public async Task InvokeAsync_WithSingleDiagnosticSeverity_UsesSpecificHeading(
        int severity,
        string heading)
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(AnalysisCompletion.Incomplete);
        ProjectAnalysisResult project = Assert.Single(analysis.Projects) with
        {
            Diagnostics =
            [
                new AnalysisDiagnostic("Analysis", "DTA5003", (AnalysisDiagnosticSeverity)severity, "A project is unavailable.")
            ]
        };

        CommandResult output = await invocation.InvokeAsync(analysis with { Projects = [project] });

        Assert.Contains($"{heading}{Environment.NewLine}", output.Output);
        Assert.DoesNotContain("Diagnostics", output.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithMixedDiagnosticSeverities_UsesDiagnosticsHeading()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(AnalysisCompletion.Incomplete);
        ProjectAnalysisResult project = Assert.Single(analysis.Projects) with
        {
            Diagnostics =
            [
                new AnalysisDiagnostic("Analysis", "DTA5003", AnalysisDiagnosticSeverity.Error, "A project is unavailable."),
                new AnalysisDiagnostic("Analysis", "DTA4001", AnalysisDiagnosticSeverity.Warning, "A reference needs review.")
            ]
        };

        CommandResult output = await invocation.InvokeAsync(analysis with { Projects = [project] });

        Assert.Contains($"Diagnostics{Environment.NewLine}", output.Output);
        Assert.Contains("Error DTA5003", output.Output);
        Assert.Contains("Warning DTA4001", output.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithCompilerWarnings_AggregatesOccurrencesButVerboseRetainsLocations()
    {
        using TidyCommandTestContext invocation = new();
        string firstPath = Path.Combine(invocation.WorkingDirectory, "First.csproj");
        string secondPath = Path.Combine(invocation.WorkingDirectory, "Second.csproj");
        ProjectAnalysisResult first = CreateProjectResult(
            firstPath,
            AnalysisCompletion.Complete,
            classification: null) with
        {
            Diagnostics =
            [
                new AnalysisDiagnostic(
                    "Compiler",
                    "CS8618",
                    AnalysisDiagnosticSeverity.Warning,
                    "Non-nullable field must contain a non-null value when exiting constructor.",
                    Location: Path.Combine(invocation.WorkingDirectory, "First.cs(10,5)")),
                new AnalysisDiagnostic(
                    "Compiler",
                    "CS8618",
                    AnalysisDiagnosticSeverity.Warning,
                    "Non-nullable field must contain a non-null value when exiting constructor.",
                    Location: "First.cs(20,5)")
            ]
        };
        ProjectAnalysisResult second = CreateProjectResult(
            secondPath,
            AnalysisCompletion.Complete,
            classification: null) with
        {
            Diagnostics =
            [
                new AnalysisDiagnostic(
                    "Compiler",
                    "CS8618",
                    AnalysisDiagnosticSeverity.Warning,
                    "Non-nullable field must contain a non-null value when exiting constructor.",
                    Location: "Second.cs(30,5)")
            ]
        };
        var analysis = new DependencyAnalysisResult(
            new ResolvedTarget(Path.Combine(invocation.WorkingDirectory, "All.slnx"), TargetType.Solution),
            MSBuildInstance: null,
            AnalysisCompletion.Complete,
            [first, second],
            Diagnostics: []);

        CommandResult normal = await invocation.InvokeAsync(analysis);
        CommandResult verbose = await invocation.InvokeAsync(analysis, "--verbose");

        Assert.Contains("Warning CS8618: 3 occurrences across 2 projects.", normal.Output);
        Assert.DoesNotContain("Non-nullable field", normal.Output);
        Assert.Contains("Non-nullable field must contain a non-null value when exiting constructor.", verbose.Output);
        Assert.DoesNotContain("First.cs(10,5)", normal.Output);
        Assert.Contains("3 occurrences across 2 projects.", verbose.Output);
        Assert.Contains(Path.Combine(invocation.WorkingDirectory, "First.cs(10,5): First"), verbose.Output);
        Assert.Contains("First.cs(20,5): First", verbose.Output);
        Assert.Contains("Second.cs(30,5): Second", verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithSharedWarnings_CountsLocationsPerProjectAndPreservesOrderedContexts()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(AnalysisCompletion.Complete);
        AnalysisDiagnostic shared = new("Compiler", "CS1030", AnalysisDiagnosticSeverity.Warning,
            "Shared [red]text[/]", TargetFramework: "net9.0", RuntimeIdentifier: "win-x64", Location: "[a].cs(2,1)");
        ProjectAnalysisResult first = Assert.Single(analysis.Projects) with
        {
            ProjectPath = Path.Combine(invocation.WorkingDirectory, "A", "Same.csproj"),
            Diagnostics =
            [
                shared,
                shared,
                shared with { TargetFramework = "net10.0", RuntimeIdentifier = "linux-x64" },
                shared with { Location = "[a].cs(1,1)" },
                shared with { Message = "Older", RuntimeIdentifier = null },
                shared with { Id = "CS0001", Location = null, TargetFramework = null }
            ]
        };
        ProjectAnalysisResult second = first with
        {
            ProjectPath = Path.Combine(invocation.WorkingDirectory, "B", "Same.csproj"),
            Diagnostics = [shared]
        };
        analysis = analysis with { Projects = [first, second] };

        CommandResult normal = await invocation.InvokeAsync(analysis);
        CommandResult verbose = await invocation.InvokeAsync(analysis, "--verbose");
        CommandResult shuffled = await invocation.InvokeAsync(analysis with
        {
            Projects = [second, first with { Diagnostics = [.. first.Diagnostics.Reverse()] }]
        }, "--verbose");

        Assert.Contains("Warning CS1030: 4 occurrences across 2 projects.", normal.Output);
        Assert.DoesNotContain("Older", normal.Output);
        Assert.DoesNotContain("Shared", normal.Output);
        string a = Path.Combine("A", "Same.csproj");
        string b = Path.Combine("B", "Same.csproj");
        string[] expected =
        [
            "Warning CS0001: 1 occurrence across 1 project.",
            "Shared [red]text[/]",
            $"Location unavailable: {a} (RID win-x64)",
            "Warning CS1030: 4 occurrences across 2 projects.",
            "Older",
            $"[a].cs(2,1): {a} (net9.0)",
            "Shared [red]text[/]",
            $"[a].cs(1,1): {a} (net9.0/win-x64)",
            $"[a].cs(2,1): {a} (net10.0/linux-x64, net9.0/win-x64)",
            $"[a].cs(2,1): {b} (net9.0/win-x64)"
        ];
        Assert.Equal(expected, WarningLines(verbose.Output));
        Assert.Equal(expected, WarningLines(shuffled.Output));

        static string[] WarningLines(string output) => [.. output
            .Split(Environment.NewLine, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .SkipWhile(line => line != "Warnings").Skip(1).TakeWhile(line => line != "Summary")];
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task InvokeAsync_WithMissingIdAndMixedDiagnostics_PreservesDetails(string? id)
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(AnalysisCompletion.Incomplete);
        AnalysisDiagnostic warning = new("Compiler", "CS1030", AnalysisDiagnosticSeverity.Warning, "Notice");
        ProjectAnalysisResult project = Assert.Single(analysis.Projects) with
        {
            Diagnostics =
            [
                warning, warning,
                warning with { Id = id, Message = "No code" },
                warning with { Severity = AnalysisDiagnosticSeverity.Error, Message = "Broken", Location = "File.cs(1,2)" },
                new AnalysisDiagnostic("NuGetAudit", "NU1903", AnalysisDiagnosticSeverity.Warning, "Vulnerability"),
                new AnalysisDiagnostic("Analysis", "DTA4001", AnalysisDiagnosticSeverity.Warning, "Review")
            ]
        };
        analysis = analysis with { Projects = [project] };

        CommandResult normal = await invocation.InvokeAsync(analysis);
        CommandResult verbose = await invocation.InvokeAsync(analysis, "--verbose");

        Assert.Equal(3, normal.ExitCode);
        Assert.Contains("Diagnostics", normal.Output);
        Assert.Contains("Warning CS1030: 1 occurrence across 1 project.", normal.Output);
        Assert.Contains("No code", normal.Output);
        Assert.Contains("Error CS1030: File.cs(1,2): Broken", normal.Output);
        Assert.Contains("Warning NU1903: Vulnerability", normal.Output);
        Assert.Contains("Warning DTA4001: Review", normal.Output);
        Assert.Contains("Location unavailable:", verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_With638Warnings_WritesSixSummaries()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(AnalysisCompletion.Complete);
        (string Id, int Count, int Projects)[] distribution =
        [
            ("CS8600", 9, 5), ("CS8601", 179, 7), ("CS8602", 312, 10),
            ("CS8603", 76, 5), ("CS8625", 28, 7), ("CS8629", 34, 3)
        ];
        ProjectAnalysisResult[] projects = [.. Enumerable.Range(0, 21).Select(index =>
            CreateProjectResult(Path.Combine(invocation.WorkingDirectory, $"P{index}.csproj"),
                AnalysisCompletion.Complete, null) with
            {
                Diagnostics = [.. distribution.SelectMany(entry => Enumerable.Range(0, entry.Count)
                    .Where(number => number % entry.Projects == index)
                    .Select(number => new AnalysisDiagnostic("Compiler", entry.Id, AnalysisDiagnosticSeverity.Warning,
                        $"Message {number}", Location: $"File.cs({number + 1},1)")))]
            })];

        CommandResult normal = await invocation.InvokeAsync(analysis with { Projects = projects });

        Assert.Equal(638, projects.Sum(project => project.Diagnostics.Count));
        Assert.Equal(distribution.Select(entry => $"Warning {entry.Id}: {entry.Count} occurrences across {entry.Projects} projects."),
            normal.Output.Split(Environment.NewLine, StringSplitOptions.TrimEntries)
                .Where(line => line.StartsWith("Warning ", StringComparison.Ordinal)));
        Assert.DoesNotContain("Message ", normal.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithMarkupCharacters_EscapesDynamicText()
    {
        using TidyCommandTestContext invocation = new();
        string path = Path.Combine(invocation.WorkingDirectory, "App[beta].csproj");
        ProjectAnalysisResult project = CreateProjectResult(
            path,
            AnalysisCompletion.Incomplete,
            DependencyClassification.PossiblyUnused);
        DependencyDeclarationClassification declaration = Assert.Single(project.Classification!.Declarations);
        declaration = declaration with
        {
            Id = "Package[preview]",
            Reasons =
            [
                new DependencyClassificationReason(
                    DependencyClassificationReasonCode.NoStaticSafeRemovalPolicy,
                    DependencyClassificationReasonKind.Blocking,
                    "Evidence [source] needs review.",
                    Evidence: [])
            ]
        };
        project = project with
        {
            Classification = project.Classification with
            {
                Declarations = [declaration]
            },
            Diagnostics =
            [
                new AnalysisDiagnostic(
                    "Analysis",
                    "DTA[5003]",
                    AnalysisDiagnosticSeverity.Error,
                    "Missing [assets] for <App> & dependencies.")
            ]
        };
        var analysis = new DependencyAnalysisResult(
            new ResolvedTarget(path, TargetType.Project),
            MSBuildInstance: null,
            AnalysisCompletion.Incomplete,
            [project],
            Diagnostics: []);

        CommandResult output = await invocation.InvokeAsync(analysis);
        CommandResult verbose = await invocation.InvokeAsync(analysis, "--verbose");

        Assert.Contains("App[beta].csproj", output.Output);
        Assert.Contains("Package[preview]", output.Output);
        Assert.Contains("DTA[5003]: Missing [assets] for <App> & dependencies.", output.Output);
        Assert.Contains("Evidence [source] needs review.", verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_RuntimeWarningsRetainOnlyAffectedContexts()
    {
        using TidyCommandTestContext invocation = new();
        var analysis = invocation.CreateResult(AnalysisCompletion.Complete, DependencyClassification.PossiblyUnused);
        var project = Assert.Single(analysis.Projects);
        var warning = new AnalysisDiagnostic("RuntimeUsage", "DTU2017", AnalysisDiagnosticSeverity.Warning,
            "Ambiguous owners for probe.", TargetFramework: "net10.0", RuntimeIdentifier: "win-x64");
        project = project with { Diagnostics = [warning, warning with { TargetFramework = "net9.0" }] };
        analysis = analysis with { Projects = [project] };
        var normal = await invocation.InvokeAsync(analysis);
        var verbose = await invocation.InvokeAsync(analysis, "--verbose");
        Assert.DoesNotContain("Contexts:", normal.Output);
        Assert.Contains("Affects 1 project", verbose.Output);
        Assert.Contains("(net10.0/win-x64)", verbose.Output);
        Assert.Contains("(net9.0/win-x64)", verbose.Output);
        Assert.DoesNotContain("linux-x64", verbose.Output);
        Assert.Equal(1, verbose.Output.Split("DTU2017", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task InvokeAsync_RuntimeDiagnosticsAndEvidenceEscapeControls()
    {
        using TidyCommandTestContext invocation = new();
        const string Literal = "C:\\项目\\Probe, Version=1.0.0.0\n\r\u001b\u0007\u0085\u2028\u2029";
        const string Escaped = @"C:\项目\Probe, Version=1.0.0.0\u000A\u000D\u001B\u0007\u0085\u2028\u2029";
        var analysis = invocation.CreateResult(AnalysisCompletion.Complete, DependencyClassification.PossiblyUnused);
        var project = Assert.Single(analysis.Projects);
        var declaration = Assert.Single(project.Classification!.Declarations);
        declaration = declaration with
        {
            Reasons = [new(DependencyClassificationReasonCode.RuntimeLoadRequestMatched,
                DependencyClassificationReasonKind.Supporting, "Request " + Literal, [])]
        };
        project = project with
        {
            Classification = project.Classification with
            {
                Declarations = [declaration]
            },
            Diagnostics = [new("RuntimeUsage", "DTU2016", AnalysisDiagnosticSeverity.Warning, "Identity " + Literal)]
        };
        analysis = analysis with { Projects = [project] };
        Assert.Contains("Identity " + Escaped, (await invocation.InvokeAsync(analysis)).Output);
        var verbose = await invocation.InvokeAsync(analysis, "--verbose");
        Assert.Contains("Identity " + Escaped, verbose.Output);
        Assert.Contains("Request " + Escaped, verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_RuntimeMatchSummarizesUncertaintyAndDeduplicatesVerboseCandidates()
    {
        using TidyCommandTestContext invocation = new();
        var analysis = invocation.CreateResult(AnalysisCompletion.Complete, DependencyClassification.PossiblyUnused);
        var project = Assert.Single(analysis.Projects);
        var declaration = Assert.Single(project.Classification!.Declarations);
        var reason = new DependencyClassificationReason(
            DependencyClassificationReasonCode.RuntimeLoadRequestMatched,
            DependencyClassificationReasonKind.Supporting,
            "Filename match only. Runtime resolution is unverified.",
            [new("Unselected native candidate for linux-x64", "runtimes/linux-x64/native/libprobe.so")]);
        declaration = declaration with { Reasons = [reason, reason] };
        project = project with { Classification = project.Classification with { Declarations = [declaration] } };
        analysis = analysis with { Projects = [project] };

        var normal = await invocation.InvokeAsync(analysis);
        var verbose = await invocation.InvokeAsync(analysis, "--verbose");
        Assert.Contains("Runtime resolution is unverified", normal.Output);
        Assert.DoesNotContain("libprobe.so", normal.Output);
        Assert.Contains("RuntimeLoadRequestMatched", verbose.Output);
        Assert.Contains("Unselected native candidate for linux-x64 evidence (1)", verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithDiagnosticEvidence_OnlyVerboseShowsEscapedDetails()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(AnalysisCompletion.Complete, DependencyClassification.Unknown);
        ProjectAnalysisResult project = Assert.Single(analysis.Projects);
        DependencyDeclarationClassification declaration = Assert.Single(project.Classification!.Declarations);
        DependencyClassificationReason reason = new(
            DependencyClassificationReasonCode.IncompleteAnalysis,
            DependencyClassificationReasonKind.Blocking,
            "Incomplete evidence.",
            [new("Diagnostic", "DTU2006", "Missing [Z].dll")]);
        DependencyClassificationReason otherContext = reason with
        {
            Evidence = [new("Diagnostic", "DTU2006", "Missing [A].dll")]
        };
        project = project with
        {
            Classification = project.Classification with
            {
                Declarations = [declaration with { Reasons = [reason, otherContext, reason] }]
            }
        };
        analysis = analysis with { Projects = [project] };

        CommandResult concise = await invocation.InvokeAsync(analysis);
        CommandResult verbose = await invocation.InvokeAsync(analysis, "--verbose");

        Assert.DoesNotContain("Missing [", concise.Output);
        Assert.Contains("Diagnostic evidence (2)", verbose.Output);
        Assert.Equal(1, verbose.Output.Split("DTU2006").Length - 1);
        Assert.Contains("DTU2006", verbose.Output);
        Assert.Contains("Missing [A].dll", verbose.Output);
        Assert.Contains("Missing [Z].dll", verbose.Output);
        Assert.True(verbose.Output.IndexOf("Missing [A].dll", StringComparison.Ordinal) <
                    verbose.Output.IndexOf("Missing [Z].dll", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvokeAsync_WithGraphFailure_SuppressesRelatedUnknownButPreservesCount()
    {
        using TidyCommandTestContext invocation = new();
        string path = Path.Combine(invocation.WorkingDirectory, "App.csproj");
        ProjectAnalysisResult project = CreateGraphFailureProject(path);
        var result = new DependencyAnalysisResult(
            new ResolvedTarget(path, TargetType.Project),
            MSBuildInstance: null,
            AnalysisCompletion.Incomplete,
            [project],
            Diagnostics: []);

        CommandResult output = await invocation.InvokeAsync(result);
        CommandResult verbose = await invocation.InvokeAsync(result, "--verbose");

        Assert.DoesNotContain("? Unknown Example.Package", output.Output);
        Assert.Contains("Affects 1 project and 1 dependency finding", output.Output);
        Assert.Contains("Unknown", output.Output);
        Assert.Contains("? Unknown Example.Package", verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithRepeatedGraphFailure_GroupsDiagnosticAndKeepsUnrelatedUnknown()
    {
        using TidyCommandTestContext invocation = new();
        string firstPath = Path.Combine(invocation.WorkingDirectory, "First.csproj");
        string secondPath = Path.Combine(invocation.WorkingDirectory, "Second.csproj");
        ProjectAnalysisResult first = CreateGraphFailureProject(firstPath);
        ProjectAnalysisResult second = CreateGraphFailureProject(secondPath);
        DependencyDeclarationClassification unrelated = CreateClassification(
            secondPath,
            DependencyClassification.Unknown).Declarations.Single();
        unrelated = unrelated with
        {
            Id = "Unrelated.Package",
            Identity = unrelated.Identity with
            {
                CanonicalDependencyId = "UNRELATED.PACKAGE",
                UnevaluatedInclude = "Unrelated.Package"
            }
        };
        second = second with
        {
            Classification = second.Classification! with
            {
                Declarations = [.. second.Classification.Declarations, unrelated]
            }
        };
        var result = new DependencyAnalysisResult(
            new ResolvedTarget(Path.Combine(invocation.WorkingDirectory, "Mixed.slnx"), TargetType.Solution),
            MSBuildInstance: null,
            AnalysisCompletion.Incomplete,
            [first, second],
            Diagnostics: []);

        CommandResult output = await invocation.InvokeAsync(result);

        Assert.Equal(3, output.ExitCode);
        Assert.Contains("? Unknown Unrelated.Package", output.Output);
        Assert.DoesNotContain("? Unknown Example.Package", output.Output);
        Assert.Contains("Affects 2 projects and 2 dependency findings", output.Output);
        Assert.Equal(1, output.Output.Split("DTA5002").Length - 1);
        Assert.Matches(@"Unknown\s+3", output.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithLongDiagnostic_DoesNotWrapRedirectedOutput()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(AnalysisCompletion.Incomplete);
        const string Message = "The project file referenced by the selected target was not found. " +
            "Restore the project and verify every solution entry before trying again.";
        ProjectAnalysisResult project = Assert.Single(analysis.Projects);
        project = project with
        {
            Diagnostics =
            [
                new AnalysisDiagnostic(
                    "Analysis",
                    "DTA5003",
                    AnalysisDiagnosticSeverity.Error,
                    Message)
            ]
        };
        analysis = analysis with { Projects = [project] };

        CommandResult output = await invocation.InvokeAsync(analysis);

        Assert.Contains($"DTA5003: {Message}", output.Output);
        Assert.DoesNotContain("\u001b[", output.Output);
    }
}

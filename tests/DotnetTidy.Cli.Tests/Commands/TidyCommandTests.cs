using System.CommandLine;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Cli.Reporting;
using DotnetTidy.Core.Discovery;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Discovery;

namespace DotnetTidy.Cli.Tests.Commands;

public sealed class TidyCommandTests : IDisposable
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task InvokeAsync_WhenAllAssetsMissing_ShowsFocusedRestoreMessage(int projectCount)
    {
        ProjectAnalysisResult[] projects = [.. Enumerable.Range(1, projectCount)
            .Select(index => CreateGraphFailureProject(Path.Combine(_workingDirectory, $"App{index}.csproj")) with
            {
                Diagnostics = [new AnalysisDiagnostic("Analysis", "DTA5004",
                    AnalysisDiagnosticSeverity.Error, "Dependency assets file was not found. Run 'dotnet restore'.")]
            })];
        string targetPath = projectCount == 1 ? projects[0].ProjectPath :
            Path.Combine(_workingDirectory, "AllMissing.slnx");
        var result = new DependencyAnalysisResult(
            new ResolvedTarget(targetPath, projectCount == 1 ? TargetType.Project : TargetType.Solution),
            MSBuildInstance: null, AnalysisCompletion.Incomplete, projects, Diagnostics: []);

        CommandResult normal = await InvokeAsync(result);
        CommandResult verbose = await InvokeAsync(result, "--verbose");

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
        ProjectAnalysisResult affected = CreateGraphFailureProject(
            Path.Combine(_workingDirectory, "Missing.csproj")) with
        {
            Diagnostics = [new AnalysisDiagnostic("Analysis", "DTA5004",
                AnalysisDiagnosticSeverity.Error, "Dependency assets file was not found. Run 'dotnet restore'.")]
        };
        ProjectAnalysisResult complete = CreateProjectResult(
            Path.Combine(_workingDirectory, "Complete.csproj"),
            AnalysisCompletion.Complete, DependencyClassification.Used);
        var result = new DependencyAnalysisResult(
            new ResolvedTarget(Path.Combine(_workingDirectory, "Mixed.slnx"), TargetType.Solution),
            MSBuildInstance: null, AnalysisCompletion.Incomplete,
            [affected, complete], Diagnostics: []);

        CommandResult report = await InvokeAsync(result);

        Assert.Equal(3, report.ExitCode);
        Assert.Contains("missing for 1 of 2 projects", report.Output);
        Assert.Contains("Complete", report.Output);
        Assert.Matches(@"Used\s+1", report.Output);
        Assert.Matches(@"Unknown\s+1", report.Output);
        Assert.DoesNotContain("DTA5004", report.Output);
    }

    private readonly string _workingDirectory = Path.Combine(
        Path.GetTempPath(),
        "DotnetTidy.Cli.Tests",
        Guid.NewGuid().ToString("N"));

    public TidyCommandTests()
    {
        Directory.CreateDirectory(_workingDirectory);
    }

    [Fact]
    public async Task InvokeAsync_WithoutOptions_PrintsAnalysisSummary()
    {
        DependencyAnalysisResult analysis = CreateResult(
            AnalysisCompletion.Complete);

        CommandResult result = await InvokeAsync(analysis);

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
        CommandResult report = await InvokeAsync(CreateResult(AnalysisCompletion.Complete));

        Assert.StartsWith("0.1.0-alpha.", AnalysisReporter.GetVersion());
        Assert.Contains($"DotnetTidy {AnalysisReporter.GetVersion()}", report.Output);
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

    [Theory]
    [InlineData((int)AnalysisDiagnosticSeverity.Error, "Errors")]
    [InlineData((int)AnalysisDiagnosticSeverity.Warning, "Warnings")]
    public async Task InvokeAsync_WithSingleDiagnosticSeverity_UsesSpecificHeading(
        int severity,
        string heading)
    {
        DependencyAnalysisResult analysis = CreateResult(AnalysisCompletion.Incomplete);
        ProjectAnalysisResult project = Assert.Single(analysis.Projects) with
        {
            Diagnostics =
            [
                new AnalysisDiagnostic("Analysis", "DTA5003", (AnalysisDiagnosticSeverity)severity, "A project is unavailable.")
            ]
        };

        CommandResult output = await InvokeAsync(analysis with { Projects = [project] });

        Assert.Contains($"{heading}{Environment.NewLine}", output.Output);
        Assert.DoesNotContain("Diagnostics", output.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithMixedDiagnosticSeverities_UsesDiagnosticsHeading()
    {
        DependencyAnalysisResult analysis = CreateResult(AnalysisCompletion.Incomplete);
        ProjectAnalysisResult project = Assert.Single(analysis.Projects) with
        {
            Diagnostics =
            [
                new AnalysisDiagnostic("Analysis", "DTA5003", AnalysisDiagnosticSeverity.Error, "A project is unavailable."),
                new AnalysisDiagnostic("Analysis", "DTA4001", AnalysisDiagnosticSeverity.Warning, "A reference needs review.")
            ]
        };

        CommandResult output = await InvokeAsync(analysis with { Projects = [project] });

        Assert.Contains($"Diagnostics{Environment.NewLine}", output.Output);
        Assert.Contains("Error DTA5003", output.Output);
        Assert.Contains("Warning DTA4001", output.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithCompilerWarnings_AggregatesOccurrencesButVerboseRetainsLocations()
    {
        string firstPath = Path.Combine(_workingDirectory, "First.csproj");
        string secondPath = Path.Combine(_workingDirectory, "Second.csproj");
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
                    Location: Path.Combine(_workingDirectory, "First.cs(10,5)")),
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
            new ResolvedTarget(Path.Combine(_workingDirectory, "All.slnx"), TargetType.Solution),
            MSBuildInstance: null,
            AnalysisCompletion.Complete,
            [first, second],
            Diagnostics: []);

        CommandResult normal = await InvokeAsync(analysis);
        CommandResult verbose = await InvokeAsync(analysis, "--verbose");

        Assert.Contains(
            "Warning CS8618: Non-nullable field must contain a non-null value when exiting constructor.",
            normal.Output);
        Assert.Contains("3 occurrences across 2 projects.", normal.Output);
        Assert.DoesNotContain("First.cs(10,5)", normal.Output);
        Assert.Contains("3 occurrences across 2 projects.", verbose.Output);
        Assert.Contains(Path.Combine(_workingDirectory, "First.cs(10,5): First"), verbose.Output);
        Assert.Contains("First.cs(20,5): First", verbose.Output);
        Assert.Contains("Second.cs(30,5): Second", verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithMarkupCharacters_EscapesDynamicText()
    {
        string path = Path.Combine(_workingDirectory, "App[beta].csproj");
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

        CommandResult output = await InvokeAsync(analysis);
        CommandResult verbose = await InvokeAsync(analysis, "--verbose");

        Assert.Contains("App[beta].csproj", output.Output);
        Assert.Contains("Package[preview]", output.Output);
        Assert.Contains("DTA[5003]: Missing [assets] for <App> & dependencies.", output.Output);
        Assert.Contains("Evidence [source] needs review.", verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_RuntimeWarningsRetainOnlyAffectedContexts()
    {
        var analysis = CreateResult(AnalysisCompletion.Complete, DependencyClassification.PossiblyUnused);
        var project = Assert.Single(analysis.Projects);
        var warning = new AnalysisDiagnostic("RuntimeUsage", "DTU2017", AnalysisDiagnosticSeverity.Warning,
            "Ambiguous owners for probe.", TargetFramework: "net10.0", RuntimeIdentifier: "win-x64");
        project = project with { Diagnostics = [warning, warning with { TargetFramework = "net9.0" }] };
        analysis = analysis with { Projects = [project] };
        var normal = await InvokeAsync(analysis);
        var verbose = await InvokeAsync(analysis, "--verbose");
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
        const string Literal = "C:\\项目\\Probe, Version=1.0.0.0\n\r\u001b\u0007\u0085\u2028\u2029";
        const string Escaped = @"C:\项目\Probe, Version=1.0.0.0\u000A\u000D\u001B\u0007\u0085\u2028\u2029";
        var analysis = CreateResult(AnalysisCompletion.Complete, DependencyClassification.PossiblyUnused);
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
        Assert.Contains("Identity " + Escaped, (await InvokeAsync(analysis)).Output);
        var verbose = await InvokeAsync(analysis, "--verbose");
        Assert.Contains("Identity " + Escaped, verbose.Output);
        Assert.Contains("Request " + Escaped, verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_RuntimeMatchSummarizesUncertaintyAndDeduplicatesVerboseCandidates()
    {
        var analysis = CreateResult(AnalysisCompletion.Complete, DependencyClassification.PossiblyUnused);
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

        var normal = await InvokeAsync(analysis);
        var verbose = await InvokeAsync(analysis, "--verbose");
        Assert.Contains("Runtime resolution is unverified", normal.Output);
        Assert.DoesNotContain("libprobe.so", normal.Output);
        Assert.Contains("RuntimeLoadRequestMatched", verbose.Output);
        Assert.Contains("Unselected native candidate for linux-x64 evidence (1)", verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_VerboseOutputLabelsSyntheticProjectReferenceAssets()
    {
        string path = Path.Combine(_workingDirectory, "App.csproj");
        ProjectAnalysisResult project = CreateProjectResult(
            path,
            AnalysisCompletion.Incomplete,
            DependencyClassification.PossiblyUnused);
        DependencyDeclarationClassification declaration = Assert.Single(project.Classification!.Declarations);
        declaration = declaration with
        {
            Reasons =
            [
                new DependencyClassificationReason(
                    DependencyClassificationReasonCode.RuntimeAssetsPresent,
                    DependencyClassificationReasonKind.Blocking,
                    "The dependency provides runtime assets.",
                    [new DependencyClassificationEvidence(
                        "Synthetic project-reference asset",
                        "bin/placeholder/Application.dll")])
            ]
        };
        project = project with
        {
            Classification = project.Classification with
            {
                Declarations = [declaration]
            }
        };
        var analysis = new DependencyAnalysisResult(
            new ResolvedTarget(path, TargetType.Project),
            MSBuildInstance: null,
            AnalysisCompletion.Incomplete,
            [project],
            Diagnostics: []);

        CommandResult output = await InvokeAsync(analysis, "--verbose");

        Assert.Contains(
            "Synthetic project-reference asset evidence (1):",
            output.Output);
        Assert.Contains(
            "bin/placeholder/Application.dll",
            output.Output);
        Assert.DoesNotContain(
            "Asset: bin/placeholder/Application.dll",
            output.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithDiagnosticEvidence_OnlyVerboseShowsEscapedDetails()
    {
        DependencyAnalysisResult analysis = CreateResult(AnalysisCompletion.Complete, DependencyClassification.Unknown);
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

        CommandResult concise = await InvokeAsync(analysis);
        CommandResult verbose = await InvokeAsync(analysis, "--verbose");

        Assert.DoesNotContain("Missing [", concise.Output);
        Assert.Contains("Diagnostic evidence (2)", verbose.Output);
        Assert.Equal(1, verbose.Output.Split("DTU2006").Length - 1);
        Assert.Contains("DTU2006", verbose.Output);
        Assert.Contains("Missing [A].dll", verbose.Output);
        Assert.Contains("Missing [Z].dll", verbose.Output);
        Assert.True(verbose.Output.IndexOf("Missing [A].dll", StringComparison.Ordinal) <
                    verbose.Output.IndexOf("Missing [Z].dll", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(12)]
    [InlineData(40)]
    [InlineData(200)]
    public void VerboseRendering_PreservesIndentationAndContent(int width)
    {
        string identity = "Example[Lib], Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
        string path = "lib/net10.0/" + new string('x', 60) + ".dll";
        DependencyAnalysisResult result = WithDeclaration(declaration => declaration with
        {
            Id = "Long[Package]" + new string('p', 45),
            Reasons = [declaration.Reasons.Single() with
            {
                Evidence = [new("Assembly", identity), new("Asset", path)]
            }]
        });
        ProjectAnalysisResult project = result.Projects.Single() with
        {
            Diagnostics = [new AnalysisDiagnostic("Compiler", "CS1000", AnalysisDiagnosticSeverity.Warning,
                "A [long] diagnostic with several words to wrap.\r\nNext line\nFinal line")]
        };
        result = result with { Projects = [project] };

        string Render()
        {
            using var writer = new StringWriter();
            var console = AnalysisReporter.CreateConsole(writer, interactive: true);
            console.Profile.Width = width;
            console.Profile.Capabilities.Ansi = false;
            AnalysisReporter.Write(result, console, _workingDirectory, verbose: true);
            return writer.ToString().ReplaceLineEndings("\n");
        }

        string output = Render();
        Assert.Equal(output, Render());
        string compact = string.Concat(output.Where(c => !char.IsWhiteSpace(c)));
        Assert.Contains("A[long]diagnosticwithseveralwordstowrap.NextlineFinalline", compact);
        Assert.Contains(identity.Replace(" ", ""), compact);
        Assert.Contains(path, compact);
        Assert.Contains("Long[Package]" + new string('p', 45) + "1.0.0", compact);
        if (width >= 40)
        {
            Assert.Contains("\n  Next line", output);
            Assert.Contains("\n  Final line", output);
            string details = output.Split("Details\n")[1].Split("Scope:")[0];
            Assert.All(details.Split('\n', StringSplitOptions.RemoveEmptyEntries), line =>
            {
                Assert.StartsWith("  ", line);
                Assert.False(string.IsNullOrWhiteSpace(line));
            });
            if (width == 40)
            {
                Assert.Contains("\n            xxxxx", details);
                Assert.Contains("\n            PublicKeyToken", details);
                Assert.Contains("\n    pppp", details);
            }
            else
            {
                Assert.Contains("NoStaticSafeRemovalPolicy (Blocking): Static evidence", details);
            }
        }
    }

    [Fact]
    public async Task VerboseRendering_SeparatesToolingEvidenceDeterministically()
    {
        DependencyClassificationReason[] reasons =
        [
            new(DependencyClassificationReasonCode.OuterBuildImportObserved,
                DependencyClassificationReasonKind.Supporting, "Imported in the outer build.",
                [new("Asset", "buildMultiTargeting/Outer.props")]),
            new(DependencyClassificationReasonCode.AnalyzerReferenceRegistered,
                DependencyClassificationReasonKind.Informational, "Registered reference.",
                [new("Asset", "analyzers/Support.dll")]),
            new(DependencyClassificationReasonCode.SourceGeneratorDiscovered,
                DependencyClassificationReasonKind.Supporting, "Discovered generator.",
                [new("Asset", "analyzers/Producer.dll")])
        ];
        var first = WithDeclaration(item => item with { Reasons = reasons });
        var second = WithDeclaration(item => item with { Reasons = [.. reasons.Reverse()] });
        string output = (await InvokeAsync(first, "--verbose")).Output;
        Assert.Equal(output, (await InvokeAsync(second, "--verbose")).Output);
        Assert.Contains("AnalyzerReferenceRegistered (Informational)", output);
        Assert.Contains("SourceGeneratorDiscovered (Supporting)", output);
        Assert.Contains("OuterBuildImportObserved (Supporting)", output);
        Assert.Equal(2, output.Split("buildMultiTargeting/Outer.props").Length);
    }

    [Fact]
    public async Task VerboseRendering_GroupsLocalizedAnalyzerAssetsWithinEachReason()
    {
        const string Base = "analyzers/dotnet/cs/";
        const string Resource = "Example[A].resources.dll";
        DependencyClassificationEvidence[] assets =
        [
            new("Asset", Base + "fr/" + Resource),
            new("Asset", Base + "Example.dll"),
            new("Asset", Base + "de/" + Resource),
            new("Asset", Base + "fr/" + Resource),
            new("Asset", Base + "zh-Hans/Other.resources.dll"),
            new("Asset", "analyzers/other/de/" + Resource),
            new("Asset", Base + "unexpected/" + Resource)
        ];
        DependencyAnalysisResult Create(IEnumerable<DependencyClassificationEvidence> items)
        {
            var reason = new DependencyClassificationReason(
                DependencyClassificationReasonCode.AnalyzerOrSourceGeneratorAssetsPresent,
                DependencyClassificationReasonKind.Blocking, "Analyzer inventory.", [.. items]);
            return WithDeclaration(declaration => declaration with
            {
                Reasons = [reason, reason, reason with
                {
                    Code = DependencyClassificationReasonCode.ResourceAssetsPresent,
                    Message = "Other resources.",
                    Evidence = [assets[0]]
                }]
            });
        }

        string output = (await InvokeAsync(Create(assets), "--verbose")).Output;
        Assert.Equal(output, (await InvokeAsync(Create(assets.Reverse()), "--verbose")).Output);
        Assert.DoesNotContain('\u001b', output);
        Assert.Contains("Asset evidence (6)", output);
        Assert.Contains(Base + "Example.dll", output);
        Assert.Contains("Localized resources (2): " + Base + "{de, fr}/" + Resource, output);
        Assert.Contains(Base + "zh-Hans/Other.resources.dll", output);
        Assert.Contains("analyzers/other/de/" + Resource, output);
        Assert.Contains(Base + "unexpected/" + Resource, output);
        Assert.Contains("Asset evidence (1)", output);
        Assert.Contains(Base + "fr/" + Resource, output);
    }

    [Fact]
    public async Task VerboseRendering_GroupsPackageResourcesByFilenameAndPreservesAllCultures()
    {
        string[] cultures = ["cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant"];
        string[] files = ["Common.resources.dll", "Engine.resources.dll", "Host.resources.dll"];
        const string Parent = "lib/net8.0/";
        var assets = files.SelectMany(file => cultures.Select(culture =>
            new DependencyClassificationEvidence("Asset", $"{Parent}{culture}/{file}")));
        var reason = new DependencyClassificationReason(
            DependencyClassificationReasonCode.ResourceAssetsPresent,
            DependencyClassificationReasonKind.Blocking, "The dependency provides resource assets.", [.. assets.Reverse()]);
        var analysis = WithDeclaration(declaration => declaration with { Reasons = [reason] });
        string output = (await InvokeAsync(analysis, "--verbose")).Output;

        Assert.Contains("ResourceAssetsPresent (Blocking): The dependency provides resource assets.", output);
        Assert.Contains("Asset evidence (39)", output);
        string[] groups = [.. output.Split(Environment.NewLine)
            .Select(line => line.TrimStart())
            .Where(line => line.StartsWith("Localized resources", StringComparison.Ordinal))];
        Assert.Equal(files.Select(file =>
            $"Localized resources (13): {Parent}{{{string.Join(", ", cultures)}}}/{file}"), groups);
    }

    [Fact]
    public async Task VerboseRendering_EmptyProjectRetainsStatusAndMultilineDiagnostics()
    {
        var result = CreateResult(AnalysisCompletion.Incomplete);
        var project = result.Projects.Single() with
        {
            Diagnostics = [new AnalysisDiagnostic("Compiler", "CS1000", AnalysisDiagnosticSeverity.Error,
                "First [line]\r\nNext\nLast")]
        };
        CommandResult command = await InvokeAsync(result with { Projects = [project] }, "--verbose");
        Assert.Equal(3, command.ExitCode);
        Assert.Contains("App  Incomplete", command.Output);
        Assert.Contains("First [line]\n  Next\n  Last\n", command.Output.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("Details", command.Output);
    }

    [Fact]
    public async Task VerboseRendering_DisambiguatesAssembliesAndShowsOnlyPresentVersions()
    {
        DependencyAnalysisResult analysis = WithDeclaration(declaration =>
        {
            var context = declaration.Contexts.Single();
            return declaration with
            {
                Contexts = [context with { Version = "2.0.0" }, context, context,
                    context with { Version = null }, context with { Version = "3.0.0", Presence = DependencyPresence.Absent }],
                Reasons = [declaration.Reasons.Single() with
                {
                    Evidence = [new("Assembly", "Example[Lib]", Path.Combine(_workingDirectory, "Z.dll")),
                        new("Assembly", "Example[Lib]", Path.Combine(_workingDirectory, "A.dll")),
                        new("Assembly", "Example[Lib]", "M.dll"), new("Assembly", "Example[Lib]", "M.dll")]
                }]
            };
        });
        string output = (await InvokeAsync(analysis, "--verbose")).Output.ReplaceLineEndings("\n");
        Assert.Contains("Used Example.Package 1.0.0, 2.0.0\n", output);
        Assert.Contains("Assembly evidence (3):\n            Example[Lib]\n              A.dll\n              M.dll\n              Z.dll", output);
        Assert.Equal(1, output.Split("Example[Lib]").Length - 1);
    }

    [Fact]
    public async Task InvokeAsync_VerboseDetails_GroupsEvidenceAndContextsDeterministically()
    {
        DependencyAnalysisResult analysis = CreateResult(
            AnalysisCompletion.Complete,
            DependencyClassification.PossiblyUnused);
        ProjectAnalysisResult project = Assert.Single(analysis.Projects);
        DependencyDeclarationClassification declaration = Assert.Single(project.Classification!.Declarations);
        DependencyClassificationEvidence[] evidence =
        [
            new("Asset", "bin/Example.dll"),
            new("Asset", "bin/Example.dll"),
            new("Asset", "lib/Example.dll")
        ];
        DependencyClassificationReason reason = declaration.Reasons.Single() with
        {
            Evidence = evidence
        };
        ContextDependencyClassification context = Assert.Single(declaration.Contexts);
        project = project with
        {
            Classification = project.Classification with
            {
                Declarations = [declaration with
                {
                    Reasons = [reason],
                    Contexts = [context, context]
                }]
            }
        };

        CommandResult output = await InvokeAsync(analysis with { Projects = [project] }, "--verbose");

        Assert.Contains("Reasons", output.Output);
        Assert.Contains("Asset evidence (2)", output.Output);
        Assert.Equal(1, output.Output.Split("bin/Example.dll").Length - 1);
        Assert.Equal(1, output.Output.Split("net10.0 / Debug / AnyCPU / no RID: PossiblyUnused").Length - 1);
        Assert.Contains("Declared at:", output.Output);
        Assert.True(output.Output.IndexOf("Reasons", StringComparison.Ordinal) <
            output.Output.IndexOf("Contexts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvokeAsync_WithGraphFailure_SuppressesRelatedUnknownButPreservesCount()
    {
        string path = Path.Combine(_workingDirectory, "App.csproj");
        ProjectAnalysisResult project = CreateGraphFailureProject(path);
        var result = new DependencyAnalysisResult(
            new ResolvedTarget(path, TargetType.Project),
            MSBuildInstance: null,
            AnalysisCompletion.Incomplete,
            [project],
            Diagnostics: []);

        CommandResult output = await InvokeAsync(result);
        CommandResult verbose = await InvokeAsync(result, "--verbose");

        Assert.DoesNotContain("? Unknown Example.Package", output.Output);
        Assert.Contains("Affects 1 project and 1 dependency finding", output.Output);
        Assert.Contains("Unknown", output.Output);
        Assert.Contains("? Unknown Example.Package", verbose.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithRepeatedGraphFailure_GroupsDiagnosticAndKeepsUnrelatedUnknown()
    {
        string firstPath = Path.Combine(_workingDirectory, "First.csproj");
        string secondPath = Path.Combine(_workingDirectory, "Second.csproj");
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
            new ResolvedTarget(Path.Combine(_workingDirectory, "Mixed.slnx"), TargetType.Solution),
            MSBuildInstance: null,
            AnalysisCompletion.Incomplete,
            [first, second],
            Diagnostics: []);

        CommandResult output = await InvokeAsync(result);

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
        DependencyAnalysisResult analysis = CreateResult(AnalysisCompletion.Incomplete);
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

        CommandResult output = await InvokeAsync(analysis);

        Assert.Contains($"DTA5003: {Message}", output.Output);
        Assert.DoesNotContain("\u001b[", output.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithCollidingProjectNames_DisplaysRelativePaths()
    {
        string first = Path.Combine(_workingDirectory, "src", "App.csproj");
        string second = Path.Combine(_workingDirectory, "tests", "App.csproj");
        var target = new ResolvedTarget(
            Path.Combine(_workingDirectory, "Mixed.slnx"),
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

        CommandResult result = await InvokeAsync(analysis);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(Path.Combine("src", "App.csproj"), result.Output);
        Assert.Contains(Path.Combine("tests", "App.csproj"), result.Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_WithProjectReferences_FormatsDependencyPathsFromWorkingDirectory(bool verbose)
    {
        DependencyAnalysisResult analysis = CreateResult(
            AnalysisCompletion.Complete,
            DependencyClassification.PossiblyUnused);
        ProjectAnalysisResult project = Assert.Single(analysis.Projects);
        DependencyDeclarationClassification package = Assert.Single(project.Classification!.Declarations);

        string first = Path.Combine("src", "My[Lib].csproj");
        string second = Path.Combine("tests", "My[Lib].csproj");
        string external = Path.GetFullPath(Path.Combine(_workingDirectory, "..", "Shared.csproj"));
        string relative = Path.Combine("..", "Relative.csproj");
        List<(string Id, string Display)> references =
        [
            (Path.Combine(_workingDirectory, first), first),
            (Path.Combine(_workingDirectory, second), second),
            (external, external),
            (relative, relative)
        ];
        if (OperatingSystem.IsWindows())
        {
            string other = _workingDirectory.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase)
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
        CommandResult result = await InvokeAsync(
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
        string sourcePath = Path.Combine(_workingDirectory, "SRC", "APP.csproj");
        string originalCaseSourcePath = Path.Combine(_workingDirectory, "src", "App.csproj");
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
                        Path.Combine(_workingDirectory, "SRC", "Assets", "Library.dll")),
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

        CommandResult result = await InvokeAsync(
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
        Assert.DoesNotContain(_workingDirectory, result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithCheckAndPossiblyUnused_ReturnsSuccessWithWarning()
    {
        DependencyAnalysisResult analysis = CreateResult(
            AnalysisCompletion.Complete,
            DependencyClassification.PossiblyUnused);

        CommandResult result = await InvokeAsync(analysis, "--check");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("! Possibly unused Example.Package 1.0.0", result.Output);
        Assert.Contains("not confirmed removable", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithCheckAndSafeToRemove_ReturnsCheckFailure()
    {
        DependencyAnalysisResult analysis = CreateResult(
            AnalysisCompletion.Complete,
            DependencyClassification.SafeToRemove);

        CommandResult result = await InvokeAsync(analysis, "--check");

        Assert.Equal(2, result.ExitCode);
    }

    [Fact]
    public async Task InvokeAsync_WithIncompleteAndSafeToRemove_PrefersIncompleteExitCode()
    {
        DependencyAnalysisResult analysis = CreateResult(
            AnalysisCompletion.Incomplete,
            DependencyClassification.SafeToRemove);

        CommandResult result = await InvokeAsync(analysis, "--check");

        Assert.Equal(3, result.ExitCode);
    }

    [Fact]
    public async Task InvokeAsync_WithCompleteUnknown_DoesNotTreatClassificationAsIncomplete()
    {
        DependencyAnalysisResult analysis = CreateResult(
            AnalysisCompletion.Complete,
            DependencyClassification.Unknown);

        CommandResult result = await InvokeAsync(analysis, "--check");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("? Unknown Example.Package 1.0.0", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithPartialSolution_PreservesSuccessfulProjectAndReturnsIncomplete()
    {
        string successfulPath = Path.Combine(_workingDirectory, "App.csproj");
        string missingPath = Path.Combine(_workingDirectory, "Missing.csproj");
        var target = new ResolvedTarget(
            Path.Combine(_workingDirectory, "App.slnx"),
            TargetType.Solution);
        ProjectAnalysisResult successful = CreateProjectResult(
            successfulPath,
            AnalysisCompletion.Complete,
            DependencyClassification.Used);
        var missing = new ProjectAnalysisResult(
            missingPath,
            IsSupported: true,
            AnalysisCompletion.Failed,
            Classification: null,
            Diagnostics:
            [
                new AnalysisDiagnostic(
                    "Analysis",
                    "DTA5003",
                    AnalysisDiagnosticSeverity.Error,
                    "The project file was not found.")
            ]);
        var analysis = new DependencyAnalysisResult(
            target,
            MSBuildInstance: null,
            AnalysisCompletion.Incomplete,
            [successful, missing],
            Diagnostics: []);

        CommandResult result = await InvokeAsync(analysis, "--verbose");

        Assert.Equal(3, result.ExitCode);
        Assert.Contains("App.csproj", result.Output);
        Assert.Contains("Missing", result.Output);
        Assert.Contains("The project file was not found.", result.Output);
    }

    [Fact]
    public async Task InvokeAsync_WithDiff_RejectsUnsupportedModeWithoutAnalysis()
    {
        bool invoked = false;

        CommandResult result = await InvokeAsync(
            async (_, _, _) =>
            {
                invoked = true;
                await Task.Yield();
                throw new InvalidOperationException();
            },
            showProgress: false,
            "--diff");

        Assert.Equal(1, result.ExitCode);
        Assert.False(invoked);
        Assert.Contains("Dependency removal and diff generation are not yet supported", result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithTargetSelectionFailure_ReturnsUsageError()
    {
        CommandResult result = await InvokeAsync(
            (_, _, _) => throw new TargetSelectionException("No project was found."),
            showProgress: false);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("No project was found.", result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithUnexpectedFailure_ReturnsFatalError()
    {
        CommandResult result = await InvokeAsync(
            (_, _, _) => throw new InvalidOperationException("SDK failed."),
            showProgress: false);

        Assert.Equal(4, result.ExitCode);
        Assert.Contains("Analysis failed: SDK failed.", result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithRedirectedWriter_DoesNotPrintProgress()
    {
        DependencyAnalysisResult analysis = CreateResult(
            AnalysisCompletion.Complete);

        CommandResult result = await InvokeAsync(
            (_, progress, _) =>
            {
                Assert.Null(progress);
                return Task.FromResult(analysis);
            },
            showProgress: true);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithConflictingModes_ReturnsError()
    {
        CommandResult result = await InvokeAsync(
            CreateResult(AnalysisCompletion.Complete),
            "--check",
            "--diff");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--check and --diff cannot be used together.", result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithConflictingTargets_ReturnsError()
    {
        CommandResult result = await InvokeAsync(
            CreateResult(AnalysisCompletion.Complete),
            "--project",
            "App.csproj",
            "--solution",
            "App.slnx");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--project and --solution cannot be used together.", result.Error);
    }

    [Fact]
    public async Task InvokeAsync_WithUnknownOption_ReturnsError()
    {
        CommandResult result = await InvokeAsync(
            CreateResult(AnalysisCompletion.Complete),
            "--unknown");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Unrecognized command or argument '--unknown'.", result.Error);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workingDirectory))
        {
            Directory.Delete(_workingDirectory, recursive: true);
        }
    }

    private Task<CommandResult> InvokeAsync(
        DependencyAnalysisResult result,
        params string[] arguments)
    {
        return InvokeAsync(
            (_, _, _) => Task.FromResult(result),
            showProgress: false,
            arguments);
    }

    private async Task<CommandResult> InvokeAsync(
        AnalysisRunner runner,
        bool showProgress,
        params string[] arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var configuration = new InvocationConfiguration
        {
            Output = output,
            Error = error
        };

        int exitCode = await TidyCommand.Create(
                runner,
                _workingDirectory,
                showProgress)
            .Parse(arguments)
            .InvokeAsync(configuration);

        return new CommandResult(
            exitCode,
            output.ToString(),
            error.ToString());
    }

    private DependencyAnalysisResult WithDeclaration(
        Func<DependencyDeclarationClassification, DependencyDeclarationClassification> update)
    {
        var result = CreateResult(AnalysisCompletion.Complete, DependencyClassification.Used);
        var project = result.Projects.Single();
        var classification = project.Classification!;
        return result with
        {
            Projects = [project with
            {
                Classification = classification with { Declarations = [update(classification.Declarations.Single())] }
            }]
        };
    }

    private DependencyAnalysisResult CreateResult(
        AnalysisCompletion completion,
        DependencyClassification? classification = null)
    {
        string projectPath = Path.Combine(_workingDirectory, "App.csproj");
        var target = new ResolvedTarget(projectPath, TargetType.Project);
        ProjectAnalysisResult project = CreateProjectResult(
            projectPath,
            completion,
            classification);

        return new DependencyAnalysisResult(
            target,
            MSBuildInstance: null,
            completion,
            [project],
            Diagnostics: []);
    }

    private static ProjectAnalysisResult CreateProjectResult(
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

    private static ProjectDependencyClassificationAnalysis CreateClassification(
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

    private static ProjectAnalysisResult CreateGraphFailureProject(string path)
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

    private sealed record CommandResult(
        int ExitCode,
        string Output,
        string Error);
}

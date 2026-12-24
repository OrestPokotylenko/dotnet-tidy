using DotnetTidy.Cli.Reporting;
using DotnetTidy.Cli.Tests.Infrastructure;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Discovery;
using static DotnetTidy.Cli.Tests.Infrastructure.AnalysisResultTestData;

namespace DotnetTidy.Cli.Tests.Reporting;

public sealed class VerboseReportingTests
{
    [Fact]
    public async Task InvokeAsync_VerboseOutputLabelsSyntheticProjectReferenceAssets()
    {
        using TidyCommandTestContext invocation = new();
        string path = Path.Combine(invocation.WorkingDirectory, "App.csproj");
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

        CommandResult output = await invocation.InvokeAsync(analysis, "--verbose");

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

    [Theory]
    [InlineData(12)]
    [InlineData(40)]
    [InlineData(200)]
    public void VerboseRendering_PreservesIndentationAndContent(int width)
    {
        using TidyCommandTestContext invocation = new();
        string identity = "Example[Lib], Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
        string path = "lib/net10.0/" + new string('x', 60) + ".dll";
        DependencyAnalysisResult result = invocation.WithDeclaration(declaration => declaration with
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
            AnalysisReporter.Write(result, console, invocation.WorkingDirectory, verbose: true);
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
            Assert.Contains("\n    Next line", output);
            Assert.Contains("\n    Final line", output);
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
        using TidyCommandTestContext invocation = new();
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
        var first = invocation.WithDeclaration(item => item with { Reasons = reasons });
        var second = invocation.WithDeclaration(item => item with { Reasons = [.. reasons.Reverse()] });
        string output = (await invocation.InvokeAsync(first, "--verbose")).Output;
        Assert.Equal(output, (await invocation.InvokeAsync(second, "--verbose")).Output);
        Assert.Contains("AnalyzerReferenceRegistered (Informational)", output);
        Assert.Contains("SourceGeneratorDiscovered (Supporting)", output);
        Assert.Contains("OuterBuildImportObserved (Supporting)", output);
        Assert.Equal(2, output.Split("buildMultiTargeting/Outer.props").Length);
    }

    [Fact]
    public async Task VerboseRendering_DisplaysInventoryLiterallyAndKeepsPhysicalPathsRelative()
    {
        using TidyCommandTestContext invocation = new();
        string physical = Path.Combine(invocation.WorkingDirectory, "physical.dll");
        string rooted = Path.Combine(invocation.WorkingDirectory, "logical.dat");
        var result = invocation.WithDeclaration(declaration => declaration with
        {
            Reasons =
            [
                new(DependencyClassificationReasonCode.AdditionalPackageFiles,
                    DependencyClassificationReasonKind.Blocking, "Additional files.",
                    [new("Example file", "tools/[red]value[/].dat")]),
                new(DependencyClassificationReasonCode.UnsupportedPackageFilePath,
                    DependencyClassificationReasonKind.Blocking, "Unsupported path.",
                    [
                        new("Example entry", rooted),
                        new("Example entry", "/bad\0file"),
                        new("Example entry", "C:/bad\nfile"),
                        new("Example entry", @"\\host\share\file"),
                        new("Example entry", "../file"),
                        new("Example entry", "\u001b[31m\u2028"),
                        new("Example entry", "<empty or whitespace-only entry>")
                    ]),
                new(DependencyClassificationReasonCode.CompileTimeAssemblyUsed,
                    DependencyClassificationReasonKind.Supporting, "Physical reference.", [new("Assembly", physical)])
            ]
        });
        var command = await invocation.InvokeAsync(result, "--verbose");
        Assert.Equal(0, command.ExitCode);
        Assert.Contains("tools/[red]value[/].dat", command.Output);
        Assert.Contains(rooted, command.Output);
        Assert.Contains(@"/bad\u0000file", command.Output);
        Assert.Contains(@"C:/bad\u000Afile", command.Output);
        Assert.Contains(@"\\host\share\file", command.Output);
        Assert.Contains("../file", command.Output);
        Assert.Contains(@"\u001B[31m\u2028", command.Output);
        Assert.Contains("<empty or whitespace-only entry>", command.Output);
        Assert.DoesNotContain('\0', command.Output);
        Assert.DoesNotContain('\u001b', command.Output);
        Assert.Contains("physical.dll", command.Output);
        Assert.DoesNotContain(physical, command.Output);
    }

    [Fact]
    public async Task VerboseRendering_GroupsLocalizedAnalyzerAssetsWithinEachReason()
    {
        using TidyCommandTestContext invocation = new();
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
            return invocation.WithDeclaration(declaration => declaration with
            {
                Reasons = [reason, reason, reason with
                {
                    Code = DependencyClassificationReasonCode.ResourceAssetsPresent,
                    Message = "Other resources.",
                    Evidence = [assets[0]]
                }]
            });
        }

        string output = (await invocation.InvokeAsync(Create(assets), "--verbose")).Output;
        Assert.Equal(output, (await invocation.InvokeAsync(Create(assets.Reverse()), "--verbose")).Output);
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
        using TidyCommandTestContext invocation = new();
        string[] cultures = ["cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant"];
        string[] files = ["Common.resources.dll", "Engine.resources.dll", "Host.resources.dll"];
        const string Parent = "lib/net8.0/";
        var assets = files.SelectMany(file => cultures.Select(culture =>
            new DependencyClassificationEvidence("Asset", $"{Parent}{culture}/{file}")));
        var reason = new DependencyClassificationReason(
            DependencyClassificationReasonCode.ResourceAssetsPresent,
            DependencyClassificationReasonKind.Blocking, "The dependency provides resource assets.", [.. assets.Reverse()]);
        var analysis = invocation.WithDeclaration(declaration => declaration with { Reasons = [reason] });
        string output = (await invocation.InvokeAsync(analysis, "--verbose")).Output;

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
        using TidyCommandTestContext invocation = new();
        var result = invocation.CreateResult(AnalysisCompletion.Incomplete);
        var project = result.Projects.Single() with
        {
            Diagnostics = [new AnalysisDiagnostic("Compiler", "CS1000", AnalysisDiagnosticSeverity.Error,
                "First [line]\r\nNext\nLast")]
        };
        CommandResult command = await invocation.InvokeAsync(result with { Projects = [project] }, "--verbose");
        Assert.Equal(3, command.ExitCode);
        Assert.Contains("App  Incomplete", command.Output);
        Assert.Contains("First [line]\n  Next\n  Last\n", command.Output.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("Details", command.Output);
    }

    [Fact]
    public async Task VerboseRendering_DisambiguatesAssembliesAndShowsOnlyPresentVersions()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.WithDeclaration(declaration =>
        {
            var context = declaration.Contexts.Single();
            return declaration with
            {
                Contexts = [context with { Version = "2.0.0" }, context, context,
                    context with { Version = null }, context with { Version = "3.0.0", Presence = DependencyPresence.Absent }],
                Reasons = [declaration.Reasons.Single() with
                {
                    Evidence = [new("Assembly", "Example[Lib]", Path.Combine(invocation.WorkingDirectory, "Z.dll")),
                        new("Assembly", "Example[Lib]", Path.Combine(invocation.WorkingDirectory, "A.dll")),
                        new("Assembly", "Example[Lib]", "M.dll"), new("Assembly", "Example[Lib]", "M.dll")]
                }]
            };
        });
        string output = (await invocation.InvokeAsync(analysis, "--verbose")).Output.ReplaceLineEndings("\n");
        Assert.Contains("Used Example.Package 1.0.0, 2.0.0\n", output);
        Assert.Contains("Assembly evidence (3):\n            Example[Lib]\n              A.dll\n              M.dll\n              Z.dll", output);
        Assert.Equal(1, output.Split("Example[Lib]").Length - 1);
    }

    [Fact]
    public async Task InvokeAsync_VerboseDetails_GroupsEvidenceAndContextsDeterministically()
    {
        using TidyCommandTestContext invocation = new();
        DependencyAnalysisResult analysis = invocation.CreateResult(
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

        CommandResult output = await invocation.InvokeAsync(analysis with { Projects = [project] }, "--verbose");

        Assert.Contains("Reasons", output.Output);
        Assert.Contains("Asset evidence (2)", output.Output);
        Assert.Equal(1, output.Output.Split("bin/Example.dll").Length - 1);
        Assert.Equal(1, output.Output.Split("net10.0 / Debug / AnyCPU / no RID: PossiblyUnused").Length - 1);
        Assert.Contains("Declared at:", output.Output);
        Assert.True(output.Output.IndexOf("Reasons", StringComparison.Ordinal) <
            output.Output.IndexOf("Contexts", StringComparison.Ordinal));
    }
}

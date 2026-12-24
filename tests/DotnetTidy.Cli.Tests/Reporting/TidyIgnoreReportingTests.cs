using DotnetTidy.Cli.Reporting;
using DotnetTidy.Cli.Tests.Infrastructure;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Exclusions;

namespace DotnetTidy.Cli.Tests.Reporting;

public sealed class TidyIgnoreReportingTests
{
    [Theory]
    [InlineData("*", 0, true)]
    [InlineData("  # comment\r\nExample.*\r!Example.Package\n Example.* ", 0, true)]
    [InlineData("Example.*\nExample.*\n!EXAMPLE.Packag?", 2, false)]
    [InlineData("!Example.Package", 2, false)]
    [InlineData("Unmatched", 2, false)]
    public async Task Check_UsesWinningRuleAndPreservesClassification(string rules, int exit, bool excluded)
    {
        using TidyCommandTestContext invocation = new();
        var result = Apply(invocation.CreateResult(AnalysisCompletion.Complete,
            DependencyClassification.SafeToRemove), rules);
        var summary = AnalysisSummary.Create(result);
        Assert.Equal(1, summary.SafeToRemove);
        Assert.Equal(excluded ? 1 : 0, summary.Excluded);
        Assert.Equal(excluded ? 0 : 1, summary.ActionableSafeToRemove);
        var report = await invocation.InvokeAsync(result, "--check");
        Assert.Equal(exit, report.ExitCode);
        Assert.Equal(!excluded, report.Output.Contains("Example.Package", StringComparison.Ordinal));
        Assert.Equal(!excluded, report.Output.Contains("Confirmed removable", StringComparison.Ordinal));
        var verbose = await invocation.InvokeAsync(result, "--verbose");
        Assert.Contains("Example.Package", verbose.Output);
        Assert.Contains("Static evidence", verbose.Output);
        if (rules == "Unmatched")
        {
            Assert.Empty(result.Exclusions.Matches);
            Assert.Equal(1, result.Exclusions.RuleCount);
            Assert.DoesNotContain("Maintenance:", verbose.Output);
        }
        else
        {
            string[] lines = rules.ReplaceLineEndings("\n").Split('\n');
            Assert.Contains($"by {lines[^1].Trim()} (.tidyignore:{lines.Length})", verbose.Output);
            Assert.Contains(excluded ? "Maintenance: excluded" : "Maintenance: explicitly included", verbose.Output);
        }
    }

    [Fact]
    public async Task Default_HidesExcludedPossibleFindingsButPreservesUnknownAndProjectIdentity()
    {
        using TidyCommandTestContext invocation = new();
        var baseline = invocation.CreateResult(AnalysisCompletion.Complete, DependencyClassification.PossiblyUnused);
        var report = await invocation.InvokeAsync(Apply(baseline, "*"));
        Assert.DoesNotContain("Example.Package", report.Output);
        Assert.Contains("Excluded from maintenance 1", report.Output);
        Assert.DoesNotContain("not confirmed removable", report.Output);
        var unknown = await invocation.InvokeAsync(Apply(invocation.CreateResult(
            AnalysisCompletion.Complete, DependencyClassification.Unknown), "*"));
        Assert.Contains("Example.Package 1.0.0 (excluded)", unknown.Output);

        var project = Assert.Single(baseline.Projects);
        var package = Assert.Single(project.Classification!.Declarations);
        var reference = package with { Identity = package.Identity with { Type = DependencyType.Project } };
        var mixed = Apply(baseline with
        {
            Projects = [project with
            {
                Classification = project.Classification with { Declarations = [reference, package] }
            }]
        }, "*");
        Assert.Equal(1, AnalysisSummary.Create(mixed).Excluded);
        Assert.Equal(1, AnalysisSummary.Create(mixed).VisiblePossiblyUnused);
        Assert.Null(mixed.Exclusions.Match(reference));
        Assert.Null(mixed.Exclusions.Match(reference with { Identity = reference.Identity with { Type = DependencyType.Unknown } }));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public async Task InvalidPolicy_DisablesFindingsAndPreservesDiagnostics(bool incomplete, int exit)
    {
        using TidyCommandTestContext invocation = new();
        var baseline = invocation.CreateResult(incomplete ? AnalysisCompletion.Incomplete : AnalysisCompletion.Complete,
            DependencyClassification.SafeToRemove);
        var project = Assert.Single(baseline.Projects);
        var result = Apply(baseline with
        {
            Projects = [project with
            {
                Diagnostics = [new AnalysisDiagnostic("NuGetAudit", "NU1903", AnalysisDiagnosticSeverity.Warning,
                    "Security warning", project.ProjectPath)]
            }]
        }, "*\n!");
        var report = await invocation.InvokeAsync(result, "--check");
        Assert.Equal(exit, report.ExitCode);
        Assert.Equal(0, AnalysisSummary.Create(result).ActionableSafeToRemove);
        Assert.DoesNotContain("Confirmed removable", report.Output);
        Assert.DoesNotContain("Example.Package", report.Output);
        Assert.Contains("NU1903", report.Output);
        Assert.Contains(".tidyignore: Line 2", report.Output);
        Assert.Equal(2, report.Output.Split("DTA6001").Length);
    }

    [Fact]
    public async Task Check_ReportsOnlyNonExcludedSafeFindings()
    {
        using TidyCommandTestContext invocation = new();
        var baseline = invocation.CreateResult(AnalysisCompletion.Complete, DependencyClassification.SafeToRemove);
        var project = Assert.Single(baseline.Projects);
        var first = Assert.Single(project.Classification!.Declarations);
        var second = first with
        {
            Id = "Other.Package",
            Identity = first.Identity with
            {
                CanonicalDependencyId = "OTHER.PACKAGE",
                SourceLine = 20
            }
        };
        var mixed = Apply(baseline with
        {
            Projects = [project with
            {
                Classification = project.Classification with { Declarations = [first, second] }
            }]
        }, "*\n!Other.Package");
        var summary = AnalysisSummary.Create(mixed);
        Assert.Equal(2, summary.SafeToRemove);
        Assert.Equal(1, summary.Excluded);
        Assert.Equal(1, summary.ActionableSafeToRemove);
        var report = await invocation.InvokeAsync(mixed, "--check");
        Assert.Equal(2, report.ExitCode);
        Assert.DoesNotContain("Example.Package", report.Output);
        Assert.Contains("Other.Package", report.Output);
        Assert.Contains("Confirmed removable", report.Output);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public async Task Check_OversizedCommentsBlockMaintenance(bool incomplete, int exit)
    {
        using TidyCommandTestContext invocation = new();
        CancellationToken ct = TestContext.Current.CancellationToken;
        var baseline = invocation.CreateResult(incomplete ? AnalysisCompletion.Incomplete : AnalysisCompletion.Complete, DependencyClassification.SafeToRemove);
        string path = Path.Combine(invocation.WorkingDirectory, ".tidyignore");
        await File.WriteAllTextAsync(path, "#" + new string('x', 65536), ct);
        var policy = await TidyIgnorePolicy.LoadAsync(baseline.Target.Path, ct);
        var result = baseline with
        {
            Exclusions = policy.Evaluate(baseline.Projects, ct),
            Diagnostics = policy.Error is { } error ? [error] : []
        };
        var declaration = Assert.Single(Assert.Single(result.Projects).Classification!.Declarations);
        Assert.False(result.Exclusions.AllowsConsideration(declaration));
        var report = await invocation.InvokeAsync(result, "--check");
        Assert.Equal(exit, report.ExitCode);
        Assert.Equal(2, report.Output.Split("DTA6001").Length);
        Assert.Contains("65536", report.Output);
        Assert.DoesNotContain("Example.Package", report.Output);
        Assert.DoesNotContain("Confirmed removable", report.Output);
    }

    private static DependencyAnalysisResult Apply(DependencyAnalysisResult result, string rules)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string path = Path.Combine(Path.GetDirectoryName(result.Target.Path)!, ".tidyignore");
        var policy = TidyIgnorePolicy.Parse(path, rules, ct);
        return result with
        {
            Exclusions = policy.Evaluate(result.Projects, ct),
            Diagnostics = policy.Error is { } error ? [error] : []
        };
    }
}

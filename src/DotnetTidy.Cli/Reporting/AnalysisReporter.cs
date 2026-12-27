using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
using DotnetTidy.Core.Domain.Exclusions;
using Spectre.Console;

namespace DotnetTidy.Cli.Reporting;

internal static class AnalysisReporter
{
    public static void Write(
        DependencyAnalysisResult result,
        TextWriter writer,
        string workingDirectory,
        bool verbose,
        bool interactive = false)
    {
        IAnsiConsole console = CreateConsole(writer, interactive);
        Write(result, console, workingDirectory, verbose);
    }

    internal static void Write(
        DependencyAnalysisResult result,
        IAnsiConsole console,
        string workingDirectory,
        bool verbose)
    {
        bool unicode = console.Profile.Capabilities.Interactive &&
            console.Profile.Capabilities.Unicode;
        string version = GetVersion();
        console.MarkupLine($"[bold]DotnetTidy {Markup.Escape(version)}[/]");
        console.WriteLine();
        console.MarkupLine($"[bold]{Markup.Escape(Path.GetFileName(result.Target.Path))}[/] " +
            $"{(unicode ? "·" : "-")} {result.Projects.Count} " +
            (result.Projects.Count == 1 ? "project" : "projects"));

        int missingAssetsProjects = result.Projects.Count(project =>
            project.Diagnostics.Any(diagnostic => diagnostic.Id == "DTA5004"));
        bool allAssetsMissing = missingAssetsProjects == result.Projects.Count;
        Dictionary<string, string> names = GetProjectNames(result.Projects, workingDirectory);
        int nameWidth = names.Values.Max(name => name.Length);
        console.WriteLine();
        if (missingAssetsProjects > 0)
        {
            console.MarkupLine("[yellow]! Dependency restore required[/]");
            console.WriteLine();
            string scope = allAssetsMissing
                ? $"all {missingAssetsProjects} {(missingAssetsProjects == 1 ? "project" : "projects")}"
                : $"{missingAssetsProjects} of {result.Projects.Count} projects";
            console.MarkupLine($"Dependency assets are missing for {scope}.");
            console.MarkupLine("Run 'dotnet restore' before analyzing the " +
                (result.Target.Type == DotnetTidy.Core.Domain.Discovery.TargetType.Solution
                    ? "solution." : "project."));
            console.WriteLine();
        }

        if (!allAssetsMissing || verbose)
        {
            foreach (ProjectAnalysisResult project in result.Projects)
            {
                (string symbol, string color, string label) = ProjectStyle(project.Completion, unicode);
                string name = names[project.ProjectPath];
                WriteIndented(console, 2, $"[{color}]{symbol}[/] {Markup.Escape(name.PadRight(nameWidth))}  " +
                    $"[{color}]{label}[/]");
                if (!verbose)
                {
                    WriteFindings(console, project, result.Exclusions, workingDirectory, unicode);
                }
            }
        }

        foreach (AnalysisDiagnostic diagnostic in result.Diagnostics)
        {
            string message = $"{diagnostic.Id} {diagnostic.Location}: {diagnostic.Message}";
            console.MarkupLine($"[red]{Markup.Escape(EscapeRuntimeControls(message))}[/]");
        }

        WriteDiagnostics(console, result.Projects, names, verbose, missingAssetsProjects > 0);
        var structuralCoverage = result.StructuralCoverage;
        WriteSummary(console, result, structuralCoverage, unicode);

        if (verbose)
        {
            WriteDetails(console, result, names, workingDirectory, unicode);
        }
        else if (result.Projects.Any(project => project.Diagnostics.Count > 0 ||
                     project.Classification?.Declarations.Count > 0))
        {
            console.MarkupLine("[grey]Run with --verbose for details.[/]");
        }

        if (result.Requests.Count > 0)
        {
            console.MarkupLine($"Scope: requested contexts {Markup.Escape(string.Join(", ", result.Requests))}");
            foreach (var project in result.Projects)
            {
                foreach (var outcome in project.Outcomes)
                {
                    var mapping = outcome.Mapping;
                    string line = $"{names[project.ProjectPath]} {mapping.Requested} -> {mapping.Effective?.ToString() ?? "unmapped"}: {outcome.Status}";
                    if (outcome.Reason is not null)
                    {
                        line += $" ({outcome.Reason})";
                    }
                    WriteIndented(console, 2, Markup.Escape(EscapeRuntimeControls(line)));
                    if (verbose)
                    {
                        foreach (var context in outcome.Evaluations)
                        {
                            WriteIndented(console, 4, Markup.Escape($"{context.TargetFramework} / {context.RuntimeIdentifier ?? "no RID"}"));
                        }
                    }
                }
            }
            console.MarkupLine($"Structural coverage: {structuralCoverage} (requested contexts only)");
            console.MarkupLine("Analysis is observational. Independent compiler authority is unavailable.");
            console.MarkupLine($"Removal coverage: {result.Coverage}");
            console.MarkupLine("Removal is not authorized, even for declarations that permit edits.");
        }
        else if (result.Target.Type == DotnetTidy.Core.Domain.Discovery.TargetType.Solution)
        {
            console.MarkupLine("[grey]Scope: project-local defaults. Solution build configuration not verified.[/]");
        }
        else
        {
            console.MarkupLine("[grey]Scope: default configuration/platform, declared TFM/RID contexts.[/]");
        }
        console.MarkupLine("[grey]No dependency files modified.[/]");
    }

    internal static string GetVersion()
    {
        return ThisAssembly.NuGetPackageVersion;
    }

    internal static IAnsiConsole CreateConsole(TextWriter writer, bool interactive)
    {
        bool color = interactive &&
            Environment.GetEnvironmentVariable("NO_COLOR") is null;
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(writer),
            Ansi = color ? AnsiSupport.Detect : AnsiSupport.No,
            ColorSystem = color ? ColorSystemSupport.Detect : ColorSystemSupport.NoColors,
            Interactive = interactive ? InteractionSupport.Yes : InteractionSupport.No
        });
        if (!interactive)
        {
            // CI detection can enable ANSI even for a redirected writer.
            console.Profile.Capabilities.Ansi = false;
            console.Profile.Capabilities.ColorSystem = ColorSystem.NoColors;
            console.Profile.Width = 4096;
        }

        return console;
    }

    private static Dictionary<string, string> GetProjectNames(
        IReadOnlyList<ProjectAnalysisResult> projects,
        string workingDirectory)
    {
        var collisions = projects.GroupBy(project =>
                Path.GetFileNameWithoutExtension(project.ProjectPath),
                StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return projects.ToDictionary(
            project => project.ProjectPath,
            project => collisions.Contains(Path.GetFileNameWithoutExtension(project.ProjectPath))
                ? Path.GetRelativePath(workingDirectory, project.ProjectPath)
                : Path.GetFileNameWithoutExtension(project.ProjectPath),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    private static void WriteIndented(IAnsiConsole console, int indent, string markup)
    {
        int width = console.Profile.Width;
        int padding = Math.Min(indent, Math.Max(0, width - 2));
        // Avoid right-padding short redirected lines, including embedded line breaks.
        if (!console.Profile.Capabilities.Interactive && markup.Length <= (width - padding) / 2)
        {
            string prefix = new(' ', padding);
            console.MarkupLine(prefix + markup.ReplaceLineEndings(Environment.NewLine + prefix));
            return;
        }

        console.Write(new Padder(new Markup(markup.ReplaceLineEndings()), new Padding(padding, 0, 0, 0))
        {
            Expand = false
        });
    }

    private static string FormatVersions(DependencyDeclarationClassification declaration)
    {
        return string.Join(", ", declaration.Contexts
            .Where(context => context.Presence == DependencyPresence.Present && context.Version is not null)
            .Select(context => context.Version!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(version => version, StringComparer.OrdinalIgnoreCase));
    }

    private static void WriteFindings(
        IAnsiConsole console,
        ProjectAnalysisResult project,
        DependencyExclusionResult exclusions,
        string workingDirectory,
        bool unicode)
    {
        DependencyDeclarationClassification[] findings = [.. (project.Classification?.Declarations ?? [])
            .Where(declaration => declaration.Classification is
                DependencyClassification.PossiblyUnused or
                DependencyClassification.SafeToRemove or
                DependencyClassification.Unknown &&
                !IsSuppressedUnknown(project, declaration))
            .OrderBy(declaration => declaration.Identity.CanonicalSourceFilePath, StringComparer.Ordinal)
            .ThenBy(declaration => declaration.Identity.SourceLine)
            .ThenBy(declaration => declaration.Id, StringComparer.OrdinalIgnoreCase)];
        foreach (DependencyDeclarationClassification declaration in findings)
        {
            if (declaration.Classification != DependencyClassification.Unknown &&
                !exclusions.AllowsConsideration(declaration))
            {
                continue;
            }

            string annotation = exclusions.Match(declaration)?.IsExclusion == true ? " (excluded)" : "";
            (string symbol, string color, string label) = ClassificationStyle(
                declaration.Classification, unicode);
            string versions = FormatVersions(declaration);
            string name = FormatDependencyForDisplay(declaration, workingDirectory);
            WriteIndented(console, 6, $"[{color}]{symbol} {label}[/] {Markup.Escape(name)}" +
                (versions.Length == 0 ? "" : $" [grey]{Markup.Escape(versions)}[/]") + annotation);
            if (declaration.Classification == DependencyClassification.PossiblyUnused)
            {
                DependencyClassificationReason? reason = declaration.Reasons.FirstOrDefault(item =>
                    item.Code is DependencyClassificationReasonCode.NoCompileTimeAssemblyUsed or
                        DependencyClassificationReasonCode.NoCompileTimeAssemblies or
                        DependencyClassificationReasonCode.ReferenceOutputAssemblyDisabled);
                if (reason is not null)
                {
                    WriteIndented(console, 8, $"[grey]{Markup.Escape(reason.Message)}[/]");
                }

                if (declaration.Reasons.Any(item =>
                        item.Code == DependencyClassificationReasonCode.AnalyzerReferenceRegistered))
                {
                    WriteIndented(console, 8, "[grey]Analyzer references are registered. Diagnostic analyzer participation was not independently verified.[/]");
                }

                if (declaration.Reasons.Any(item => item.Code is
                    DependencyClassificationReasonCode.RuntimeLoadRequestMatched or
                    DependencyClassificationReasonCode.TransitiveRuntimeLoadRequestMatched))
                {
                    WriteIndented(console, 8, "[grey]A load request matches a direct or transitive asset by name. Runtime resolution is unverified.[/]");
                }
                else if (declaration.Reasons.Any(item => item.Code is
                    DependencyClassificationReasonCode.RuntimeAssetsPresent or
                    DependencyClassificationReasonCode.NativeAssetsPresent or
                    DependencyClassificationReasonCode.RuntimeTargetsPresent))
                {
                    WriteIndented(console, 8, "[grey]Runtime assets or RID candidates are available. Reflection, configuration and deployment may affect usage.[/]");
                }
            }
        }
    }

    private static void WriteDiagnostics(
        IAnsiConsole console,
        IReadOnlyList<ProjectAnalysisResult> projects,
        Dictionary<string, string> names,
        bool verbose,
        bool restoreMessageShown)
    {
        var diagnostics = projects.SelectMany(project => project.Diagnostics
                .Where(diagnostic => diagnostic.Severity != AnalysisDiagnosticSeverity.Info &&
                    (verbose || !restoreMessageShown || diagnostic.Id != "DTA5004"))
                .Select(diagnostic => (Project: project, Diagnostic: diagnostic)))
            .GroupBy(item => CreateDiagnosticGroupKey(item.Diagnostic))
            .OrderBy(group => group.Key.Severity)
            .ThenBy(group => group.Key.Id, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Message, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Location, StringComparer.Ordinal)
            .ToArray();
        if (diagnostics.Length == 0)
        {
            return;
        }

        console.WriteLine();
        string heading = diagnostics.All(group =>
                group.Key.Severity == AnalysisDiagnosticSeverity.Error)
            ? "Errors"
            : diagnostics.All(group =>
                group.Key.Severity == AnalysisDiagnosticSeverity.Warning)
                ? "Warnings"
                : "Diagnostics";
        console.MarkupLine($"[bold]{heading}[/]");
        foreach (var group in diagnostics)
        {
            if (group.Key is { Source: "Compiler", Severity: AnalysisDiagnosticSeverity.Warning } &&
                !string.IsNullOrWhiteSpace(group.Key.Id))
            {
                WriteCompilerWarnings(console, group.Key.Id, group, names, verbose);
                continue;
            }

            bool error = group.Key.Severity == AnalysisDiagnosticSeverity.Error;
            string color = error ? "red" : "yellow";
            string label = error ? "Error" : "Warning";
            bool compilerWarning = group.Key.Source == "Compiler" && !error;
            string location = group.Key.Location is null ? "" : $"{Markup.Escape(group.Key.Location)}: ";
            string[] affected = [.. group.Select(item => names[item.Project.ProjectPath])
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)];
            int occurrenceCount = group.Count();
            string message = group.Key.Source == "RuntimeUsage"
                ? EscapeRuntimeControls(group.Key.Message) : group.Key.Message;
            WriteIndented(console, 2, $"[{color}]{label}[/] " +
                (group.Key.Id is null ? "" : $"{Markup.Escape(group.Key.Id)}: ") +
                location + Markup.Escape(message));
            if (compilerWarning)
            {
                string compilerWarningCount = $"{occurrenceCount} {(occurrenceCount == 1 ? "occurrence" : "occurrences")} across " +
                    $"{affected.Length} {(affected.Length == 1 ? "project" : "projects")}.";
                WriteIndented(console, 4, $"[grey]{Markup.Escape(compilerWarningCount)}[/]");
                if (verbose)
                {
                    foreach (var item in group.OrderBy(item => item.Diagnostic.Location, StringComparer.Ordinal))
                    {
                        string detailLocation = item.Diagnostic.Location is null
                            ? "Location unavailable"
                            : item.Diagnostic.Location;
                        WriteIndented(console, 4, $"[grey]{Markup.Escape(detailLocation)}: " +
                            $"{Markup.Escape(names[item.Project.ProjectPath])}[/]");
                    }
                }

                continue;
            }

            int suppressed = verbose || group.Key.Id is not ("DTA5001" or "DTA5002" or "DTA5004") ? 0 : group
                .Select(item => item.Project)
                .DistinctBy(project => project.ProjectPath)
                .Sum(project => IsGraphFailure(project) ?
                    project.Classification?.Declarations.Count(declaration =>
                        IsSuppressedUnknown(project, declaration)) ?? 0 : 0);
            string count = $"Affects {affected.Length} {(affected.Length == 1 ? "project" : "projects")}" +
                (suppressed == 0 ? "" : $" and {suppressed} dependency {(suppressed == 1 ? "finding" : "findings")}");
            WriteIndented(console, 4, verbose
                ? $"[grey]{Markup.Escape(count)}: {Markup.Escape(string.Join(", ", affected))}[/]"
                : $"[grey]{Markup.Escape(count)}.[/]");
            if (verbose && group.Key.Source is "NuGetAudit" or "NuGetAuditAvailability" or "NuGetAssets" or "RuntimeUsage")
            {
                string[] contexts = [.. group
                    .Where(item => item.Diagnostic.TargetFramework is not null)
                    .Select(item => (Project: item.Diagnostic.ProjectPath ?? item.Project.ProjectPath, item.Diagnostic))
                    .Where(item => names.ContainsKey(item.Project))
                    .Select(item => $"{names[item.Project]} ({item.Diagnostic.TargetFramework}" +
                        (item.Diagnostic.RuntimeIdentifier is null ? "" : $"/{item.Diagnostic.RuntimeIdentifier}") + ")")
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(context => context, StringComparer.Ordinal)];
                if (contexts.Length > 0)
                {
                    WriteIndented(console, 4, $"[grey]Contexts: {Markup.Escape(string.Join(", ", contexts))}[/]");
                }
            }
        }
    }

    private static void WriteCompilerWarnings(
        IAnsiConsole console,
        string id,
        IEnumerable<(ProjectAnalysisResult Project, AnalysisDiagnostic Diagnostic)> warnings,
        Dictionary<string, string> names,
        bool verbose)
    {
        var projects = warnings.GroupBy(item => item.Project.ProjectPath, names.Comparer).ToArray();
        // A single source occurrence can be reported by several framework/RID compilations.
        var occurrences = projects.SelectMany(project => project
            .GroupBy(item => (item.Diagnostic.Message, item.Diagnostic.Location))
            .Select(group => new { Path = project.Key, group.Key.Message, group.Key.Location, Items = group }))
            .ToArray();
        WriteIndented(console, 2, $"[yellow]Warning[/] {Markup.Escape(id)}: " +
            $"[grey]{occurrences.Length} {(occurrences.Length == 1 ? "occurrence" : "occurrences")} across " +
            $"{projects.Length} {(projects.Length == 1 ? "project" : "projects")}.[/]");
        if (!verbose)
        {
            return;
        }

        foreach (var message in occurrences.GroupBy(item => item.Message).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            WriteIndented(console, 4, Markup.Escape(message.Key));
            foreach (var occurrence in message.OrderBy(item => item.Path, StringComparer.Ordinal)
                .ThenBy(item => item.Location, StringComparer.Ordinal))
            {
                string[] contexts = [.. occurrence.Items
                    .Select(item => item.Diagnostic)
                    .Select(diagnostic => (diagnostic.TargetFramework, diagnostic.RuntimeIdentifier) switch
                    {
                        (null, null) => null,
                        (null, string rid) => $"RID {rid}",
                        (string tfm, null) => tfm,
                        (string tfm, string rid) => $"{tfm}/{rid}"
                    })
                    .OfType<string>()
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)];
                string suffix = contexts.Length == 0 ? "" : $" ({string.Join(", ", contexts)})";
                string detail = $"{occurrence.Location ?? "Location unavailable"}: {names[occurrence.Path]}{suffix}";
                WriteIndented(console, 6, $"[grey]{Markup.Escape(detail)}[/]");
            }
        }
    }

    private static string EscapeRuntimeControls(string text)
    {
        System.Text.StringBuilder? escaped = null;
        for (int i = 0; i < text.Length; i++)
        {
            char value = text[i];
            if (char.IsControl(value) || value is '\u2028' or '\u2029')
            {
                escaped ??= new System.Text.StringBuilder(text.Length).Append(text, 0, i);
                escaped.Append("\\u").Append(((int)value).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                escaped?.Append(value);
            }
        }

        return escaped?.ToString() ?? text;
    }

    private static DiagnosticGroupKey CreateDiagnosticGroupKey(AnalysisDiagnostic diagnostic)
    {
        bool aggregateCompilerWarning = diagnostic.Source == "Compiler" &&
            diagnostic.Severity == AnalysisDiagnosticSeverity.Warning;
        return new DiagnosticGroupKey(
            diagnostic.Source,
            diagnostic.Severity,
            diagnostic.Id,
            aggregateCompilerWarning && !string.IsNullOrWhiteSpace(diagnostic.Id) ? "" : diagnostic.Message,
            aggregateCompilerWarning ? null : diagnostic.Location);
    }

    private sealed record DiagnosticGroupKey(
        string Source,
        AnalysisDiagnosticSeverity Severity,
        string? Id,
        string Message,
        string? Location);

    private static void WriteSummary(IAnsiConsole console, DependencyAnalysisResult result,
        RemovalCoverage structuralCoverage, bool unicode)
    {
        AnalysisSummary summary = AnalysisSummary.Create(result);
        string separator = unicode ? "·" : "-";
        console.WriteLine();
        console.MarkupLine("[bold]Summary[/]");
        WriteCount(console, "Used", summary.Used, "green");
        WriteCount(console, "Possibly unused", summary.PossiblyUnused, "yellow");
        WriteCount(console, "Unknown", summary.Unknown, "grey");
        if (summary.Ignored > 0)
        {
            WriteCount(console, "Ignored", summary.Ignored, "grey");
        }
        if (summary.SafeToRemove > 0)
        {
            string label = summary.SafeToRemove == summary.ActionableSafeToRemove
                ? "Safe to remove"
                : "Safe to remove (classification only)";
            WriteCount(console, label, summary.SafeToRemove, "red");
        }
        if (summary.Excluded > 0)
        {
            WriteCount(console, "Excluded from maintenance", summary.Excluded, "grey");
        }
        console.WriteLine();
        if (result.Completion != AnalysisCompletion.Complete)
        {
            console.MarkupLine($"[yellow]! Analysis incomplete[/] [grey]{separator} {summary.CompleteProjects}/{result.Projects.Count} projects complete[/]");
        }
        else if (!result.Exclusions.IsValid)
        {
            console.MarkupLine("[red]Invalid maintenance configuration. Maintenance disabled.[/]");
        }
        else if (structuralCoverage == RemovalCoverage.Incomplete)
        {
            console.MarkupLine($"[yellow]! Analysis incomplete[/] [grey]{separator} requested contexts could not all be verified[/]");
        }
        else if (summary.ActionableSafeToRemove > 0)
        {
            console.MarkupLine($"[red]x Confirmed removable dependencies found[/] [grey]{separator} {summary.CompleteProjects}/{result.Projects.Count} projects complete[/]");
        }
        else if (summary.VisiblePossiblyUnused > 0)
        {
            string status = structuralCoverage == RemovalCoverage.Complete ? "Analysis complete. " : "";
            console.MarkupLine($"[yellow]! {status}Possibly unused (not confirmed removable)[/] [grey]{separator} {summary.CompleteProjects}/{result.Projects.Count} projects complete[/]");
        }
        else
        {
            console.MarkupLine($"[green]{(unicode ? "✓" : "+")} Analysis complete[/] [grey]{separator} {summary.CompleteProjects}/{result.Projects.Count} projects complete[/]");
        }
        console.WriteLine();
    }

    private static void WriteCount(IAnsiConsole console, string name, int count, string color)
    {
        WriteIndented(console, 2, $"[{color}]{Markup.Escape(name.PadRight(18))} {count}[/]");
    }

    private static bool IsGraphFailure(ProjectAnalysisResult project)
    {
        return project.Diagnostics.Any(diagnostic =>
            diagnostic.Id is "DTA5001" or "DTA5002" or "DTA5004");
    }

    private static bool IsSuppressedUnknown(
        ProjectAnalysisResult project,
        DependencyDeclarationClassification declaration)
    {
        return IsGraphFailure(project) &&
               declaration.Classification == DependencyClassification.Unknown &&
               declaration.Contexts.Any(context => context.Presence == DependencyPresence.Present) &&
               declaration.Contexts.Where(context => context.Presence == DependencyPresence.Present)
                   .All(context => context.Reasons.Any(reason =>
                       reason.Code == DependencyClassificationReasonCode.MissingDependencyGraph));
    }

    private static void WriteDetails(
        IAnsiConsole console,
        DependencyAnalysisResult result,
        Dictionary<string, string> names,
        string workingDirectory,
        bool unicode)
    {
        if (result.MSBuildInstance is null &&
            !result.Projects.Any(project => project.Classification?.Declarations.Count > 0))
        {
            return;
        }

        console.MarkupLine("[bold]Details[/]");
        if (result.MSBuildInstance is not null)
        {
            WriteIndented(console, 2, $"[grey]MSBuild {result.MSBuildInstance.Version}: {Markup.Escape(result.MSBuildInstance.MSBuildPath)}[/]");
        }

        foreach (ProjectAnalysisResult project in result.Projects)
        {
            if (project.Classification is null || project.Classification.Declarations.Count == 0)
            {
                continue;
            }

            WriteIndented(console, 2, $"[bold]{Markup.Escape(names[project.ProjectPath])}[/]");
            foreach (DependencyDeclarationClassification declaration in project.Classification.Declarations
                         .OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase))
            {
                (string symbol, string color, string label) = ClassificationStyle(declaration.Classification, unicode);
                string name = FormatDependencyForDisplay(declaration, workingDirectory);
                string versions = declaration.Identity.Type == DependencyType.Package ? FormatVersions(declaration) : "";
                WriteIndented(console, 4, $"[{color}]{symbol} {label}[/] {Markup.Escape(name)}" +
                    (versions.Length == 0 ? "" : $" [grey]{Markup.Escape(versions)}[/]"));
                if (result.Exclusions.Match(declaration) is { } rule)
                {
                    string state = rule.IsExclusion ? "excluded" : "explicitly included";
                    string source = FormatPathForDisplay(result.Exclusions.SourcePath!, workingDirectory);
                    string detail = $"Maintenance: {state} by {rule.Pattern} ({source}:{rule.Line})";
                    WriteIndented(console, 6, Markup.Escape(EscapeRuntimeControls(detail)));
                }
                WriteReasons(console, declaration.Reasons, workingDirectory);
                WriteContexts(console, declaration.Contexts);
                if (declaration.Identity.SourceLine > 0)
                {
                    string sourcePath = declaration.SourceFilePath ??
                        declaration.Identity.CanonicalSourceFilePath;
                    WriteIndented(console, 6, $"[grey]Declared at: {Markup.Escape(FormatPathForDisplay(sourcePath, workingDirectory))}:{declaration.Identity.SourceLine}[/]");
                }
            }
        }
    }

    private static string FormatDependencyForDisplay(
        DependencyDeclarationClassification declaration,
        string workingDirectory)
    {
        return declaration.Identity.Type == DependencyType.Project
            ? FormatPathForDisplay(declaration.Id, workingDirectory)
            : declaration.Id;
    }

    private static string FormatPathForDisplay(string value, string workingDirectory)
    {
        if (!Path.IsPathRooted(value))
        {
            return value;
        }

        string fullWorkingDirectory = Path.GetFullPath(workingDirectory);
        string fullPath = Path.GetFullPath(value);
        string relativePath = Path.GetRelativePath(fullWorkingDirectory, fullPath);
        if (relativePath == "." ||
            (!relativePath.Equals("..", StringComparison.Ordinal) &&
             !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
             !Path.IsPathRooted(relativePath)))
        {
            return relativePath;
        }

        return value;
    }

    private static void WriteReasons(
        IAnsiConsole console,
        IReadOnlyList<DependencyClassificationReason> reasons,
        string workingDirectory)
    {
        if (reasons.Count == 0)
        {
            return;
        }

        WriteIndented(console, 6, "[grey]Reasons[/]");
        foreach (var group in reasons
                     .GroupBy(reason => (reason.Code, reason.Kind, reason.Message))
                     .OrderBy(group => group.Key.Code)
                     .ThenBy(group => group.Key.Message, StringComparer.Ordinal)
                     .ThenBy(group => group.Key.Kind))
        {
            var reason = group.Key;
            string message = reason.Code is DependencyClassificationReasonCode.RuntimeLoadRequestMatched or
                DependencyClassificationReasonCode.TransitiveRuntimeLoadRequestMatched
                ? EscapeRuntimeControls(reason.Message) : reason.Message;
            WriteIndented(console, 8, $"[grey]{reason.Code} ({reason.Kind}):[/] {Markup.Escape(message)}");
            foreach (var origin in group.Select(item => item.Origin).OfType<ProjectMapping>().Distinct()
                         .OrderBy(item => item.Requested.ToString(), StringComparer.Ordinal))
            {
                WriteIndented(console, 10, Markup.Escape($"Outer build {origin.Requested} -> {origin.Effective}"));
            }
            foreach (IGrouping<string, DependencyClassificationEvidence> evidenceGroup in group
                         .SelectMany(item => item.Evidence)
                         .GroupBy(evidence => evidence.Kind, StringComparer.Ordinal)
                         .OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                DependencyClassificationEvidence[] evidence = [.. evidenceGroup
                    .DistinctBy(item => (item.Value, item.Detail))
                    .OrderBy(item => item.Value, StringComparer.Ordinal)
                    .ThenBy(item => item.Detail, StringComparer.Ordinal)];
                WriteIndented(console, 10, $"[grey]{Markup.Escape(evidenceGroup.Key)} evidence ({evidence.Length}):[/]");
                if (evidenceGroup.Key == "Asset" && reason.Code is
                    DependencyClassificationReasonCode.AnalyzerOrSourceGeneratorAssetsPresent or
                    DependencyClassificationReasonCode.AnalyzerReferenceRegistered or
                    DependencyClassificationReasonCode.ResourceAssetsPresent)
                {
                    WriteAssetsWithLocalizedResources(console, evidence, workingDirectory);
                    continue;
                }

                foreach (var values in evidence.GroupBy(item => item.Value, StringComparer.Ordinal))
                {
                    string display = reason.Code is DependencyClassificationReasonCode.AdditionalPackageFiles or
                        DependencyClassificationReasonCode.UnsupportedPackageFilePath
                        ? EscapeRuntimeControls(values.Key)
                        : FormatPathForDisplay(values.Key, workingDirectory);
                    WriteIndented(console, 12, Markup.Escape(display));
                    if (evidenceGroup.Key == "Assembly" && values.Count() > 1)
                    {
                        // Sort after relativizing so drive letters and Unix roots cannot change display order.
                        var paths = values.Select(item => string.IsNullOrWhiteSpace(item.Detail)
                                ? "Path unavailable"
                                : FormatPathForDisplay(item.Detail, workingDirectory))
                            .Order(StringComparer.Ordinal);
                        foreach (string path in paths)
                        {
                            WriteIndented(console, 14, Markup.Escape(path));
                        }
                    }
                    else if (evidenceGroup.Key == "Diagnostic")
                    {
                        foreach (var item in values)
                        {
                            if (!string.IsNullOrWhiteSpace(item.Detail))
                            {
                                WriteIndented(console, 14, Markup.Escape(item.Detail));
                            }
                        }
                    }
                }
            }
        }
    }

    private static void WriteAssetsWithLocalizedResources(
        IAnsiConsole console,
        DependencyClassificationEvidence[] evidence,
        string workingDirectory)
    {
        var resources = new Dictionary<(string Directory, string File), List<string>>();
        foreach (var item in evidence)
        {
            string path = item.Value;
            // NuGet inventory paths use forward slashes. Keep unrecognized layouts verbatim.
            int file = path.LastIndexOf('/');
            if (file > 0 && path.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
            {
                int parent = path.LastIndexOf('/', file - 1);
                string culture = path[(parent + 1)..file];
                if (parent >= 0 && System.Text.RegularExpressions.Regex.IsMatch(
                    culture, @"\A[a-z]{2,3}(?:-[a-zA-Z0-9]{2,8})*\z"))
                {
                    var key = (path[..parent], path[(file + 1)..]);
                    if (!resources.TryGetValue(key, out var cultures))
                    {
                        cultures = [];
                        resources.Add(key, cultures);
                    }

                    cultures.Add(culture);
                    continue;
                }
            }

            WriteIndented(console, 12, Markup.Escape(FormatPathForDisplay(path, workingDirectory)));
        }

        foreach (var group in resources.OrderBy(pair => pair.Key.Directory, StringComparer.Ordinal)
                     .ThenBy(pair => pair.Key.File, StringComparer.Ordinal))
        {
            if (group.Value.Count == 1)
            {
                WriteIndented(console, 12, Markup.Escape($"{group.Key.Directory}/{group.Value[0]}/{group.Key.File}"));
                continue;
            }

            string cultures = string.Join(", ", group.Value);
            string path = $"{group.Key.Directory}/{{{cultures}}}/{group.Key.File}";
            WriteIndented(console, 12, $"[grey]Localized resources ({group.Value.Count}):[/] {Markup.Escape(path)}");
        }
    }

    private static void WriteContexts(
        IAnsiConsole console,
        IReadOnlyList<ContextDependencyClassification> contexts)
    {
        if (contexts.Count == 0)
        {
            return;
        }

        WriteIndented(console, 6, "[grey]Contexts[/]");
        foreach (string context in contexts
                     .Select(FormatContext)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(context => context, StringComparer.Ordinal))
        {
            WriteIndented(console, 8, $"[grey]{Markup.Escape(context)}[/]");
        }
    }

    private static string FormatContext(ContextDependencyClassification context)
    {
        string selection = context.Context.SolutionSelection is { } pair ? $"Solution {pair} / " : "";
        return $"{selection}{context.Context.TargetFramework} / {context.Context.Configuration} / " +
            $"{context.Context.Platform} / {context.Context.RuntimeIdentifier ?? "no RID"}: " +
            $"{context.Classification?.ToString() ?? "absent"}";
    }

    internal static (string Symbol, string Color, string Label) ProjectStyle(AnalysisCompletion status, bool unicode)
    {
        return status switch
        {
            AnalysisCompletion.Complete => (unicode ? "✓" : "+", "green", "Complete"),
            AnalysisCompletion.Incomplete => ("!", "yellow", "Incomplete"),
            _ => (unicode ? "✗" : "x", "red", "Failed")
        };
    }

    private static (string Symbol, string Color, string Label) ClassificationStyle(
        DependencyClassification classification, bool unicode)
    {
        return classification switch
        {
            DependencyClassification.Used => (unicode ? "✓" : "+", "green", "Used"),
            DependencyClassification.PossiblyUnused => ("!", "yellow", "Possibly unused"),
            DependencyClassification.Unknown => ("?", "grey", "Unknown"),
            DependencyClassification.Ignored => (unicode ? "–" : "-", "grey", "Ignored"),
            _ => (unicode ? "✗" : "x", "red", "Safe to remove")
        };
    }
}

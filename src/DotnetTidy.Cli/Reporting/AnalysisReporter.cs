using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Dependencies;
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
                console.MarkupLine($"  [{color}]{symbol}[/] {Markup.Escape(name.PadRight(nameWidth))}  " +
                    $"[{color}]{label}[/]");
                if (!verbose)
                {
                    WriteFindings(console, project, workingDirectory, unicode);
                }
            }
        }

        WriteDiagnostics(console, result.Projects, names, verbose, missingAssetsProjects > 0);
        WriteSummary(console, result, unicode);

        if (verbose)
        {
            WriteDetails(console, result, names, workingDirectory, unicode);
        }
        else if (result.Projects.Any(project => project.Diagnostics.Count > 0 ||
                     project.Classification?.Declarations.Count > 0))
        {
            console.MarkupLine("[grey]Run with --verbose for details.[/]");
        }

        console.MarkupLine("[grey]Scope: default configuration/platform, declared TFM/RID contexts.[/]");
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

    private static void WriteFindings(
        IAnsiConsole console,
        ProjectAnalysisResult project,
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
            (string symbol, string color, string label) = ClassificationStyle(
                declaration.Classification, unicode);
            string versions = string.Join(", ", declaration.Contexts
                .Where(context => context.Presence == DependencyPresence.Present && context.Version is not null)
                .Select(context => context.Version!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(version => version, StringComparer.OrdinalIgnoreCase));
            string name = FormatDependencyForDisplay(declaration, workingDirectory);
            console.MarkupLine($"      [{color}]{symbol} {label}[/] {Markup.Escape(name)}" +
                (versions.Length == 0 ? "" : $" [grey]{Markup.Escape(versions)}[/]"));
            if (declaration.Classification == DependencyClassification.PossiblyUnused)
            {
                DependencyClassificationReason? reason = declaration.Reasons.FirstOrDefault(item =>
                    item.Code is DependencyClassificationReasonCode.NoCompileTimeAssemblyUsed or
                        DependencyClassificationReasonCode.NoCompileTimeAssemblies or
                        DependencyClassificationReasonCode.ReferenceOutputAssemblyDisabled);
                if (reason is not null)
                {
                    console.MarkupLine($"        [grey]{Markup.Escape(reason.Message)}[/]");
                }

                if (declaration.Reasons.Any(item => item.Code is
                    DependencyClassificationReasonCode.RuntimeAssetsPresent or
                    DependencyClassificationReasonCode.NativeAssetsPresent or
                    DependencyClassificationReasonCode.RuntimeTargetsPresent))
                {
                    console.MarkupLine("        [grey]Runtime or native assets are applicable evidence, not proof of runtime usage; reflection, configuration, convention-based loading, and deployment behavior may be incomplete.[/]");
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
            bool error = group.Key.Severity == AnalysisDiagnosticSeverity.Error;
            string color = error ? "red" : "yellow";
            string label = error ? "Error" : "Warning";
            bool compilerWarning = group.Key.Source == "Compiler" && !error;
            string location = group.Key.Location is null ? "" : $"{Markup.Escape(group.Key.Location)}: ";
            string[] affected = [.. group.Select(item => names[item.Project.ProjectPath])
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)];
            int occurrenceCount = group.Count();
            console.MarkupLine($"  [{color}]{label}[/] " +
                (group.Key.Id is null ? "" : $"{Markup.Escape(group.Key.Id)}: ") +
                location + Markup.Escape(group.Key.Message));
            if (compilerWarning)
            {
                string compilerWarningCount = $"{occurrenceCount} {(occurrenceCount == 1 ? "occurrence" : "occurrences")} across " +
                    $"{affected.Length} {(affected.Length == 1 ? "project" : "projects")}.";
                console.MarkupLine($"    [grey]{Markup.Escape(compilerWarningCount)}[/]");
                if (verbose)
                {
                    foreach (var item in group.OrderBy(item => item.Diagnostic.Location, StringComparer.Ordinal))
                    {
                        string detailLocation = item.Diagnostic.Location is null
                            ? "Location unavailable"
                            : item.Diagnostic.Location;
                        console.MarkupLine($"    [grey]{Markup.Escape(detailLocation)}: " +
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
            console.MarkupLine(verbose
                ? $"    [grey]{Markup.Escape(count)}: {Markup.Escape(string.Join(", ", affected))}[/]"
                : $"    [grey]{Markup.Escape(count)}.[/]");
            if (verbose && group.Key.Source is "NuGetAudit" or "NuGetAuditAvailability" or "NuGetAssets")
            {
                string[] contexts = [.. group
                    .Select(item => item.Diagnostic)
                    .Where(diagnostic => diagnostic.TargetFramework is not null &&
                        diagnostic.ProjectPath is not null && names.ContainsKey(diagnostic.ProjectPath))
                    .Select(diagnostic => $"{names[diagnostic.ProjectPath!]} ({diagnostic.TargetFramework}" +
                        (diagnostic.RuntimeIdentifier is null ? "" : $"/{diagnostic.RuntimeIdentifier}") + ")")
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(context => context, StringComparer.Ordinal)];
                if (contexts.Length > 0)
                {
                    console.MarkupLine($"    [grey]Contexts: {Markup.Escape(string.Join(", ", contexts))}[/]");
                }
            }
        }
    }

    private static DiagnosticGroupKey CreateDiagnosticGroupKey(AnalysisDiagnostic diagnostic)
    {
        bool aggregateCompilerWarning = diagnostic.Source == "Compiler" &&
            diagnostic.Severity == AnalysisDiagnosticSeverity.Warning;
        return new DiagnosticGroupKey(
            diagnostic.Source,
            diagnostic.Severity,
            diagnostic.Id,
            diagnostic.Message,
            aggregateCompilerWarning ? null : diagnostic.Location);
    }

    private sealed record DiagnosticGroupKey(
        string Source,
        AnalysisDiagnosticSeverity Severity,
        string? Id,
        string Message,
        string? Location);

    private static void WriteSummary(IAnsiConsole console, DependencyAnalysisResult result, bool unicode)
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
            WriteCount(console, "Safe to remove", summary.SafeToRemove, "red");
        }
        console.WriteLine();
        if (result.Completion != AnalysisCompletion.Complete)
        {
            console.MarkupLine($"[yellow]! Analysis incomplete[/] [grey]{separator} {summary.CompleteProjects}/{result.Projects.Count} projects complete[/]");
        }
        else if (summary.SafeToRemove > 0)
        {
            console.MarkupLine($"[red]x Confirmed removable dependencies found[/] [grey]{separator} {summary.CompleteProjects}/{result.Projects.Count} projects complete[/]");
        }
        else if (summary.PossiblyUnused > 0)
        {
            console.MarkupLine($"[yellow]! Possibly unused (not confirmed removable)[/] [grey]{separator} {summary.CompleteProjects}/{result.Projects.Count} projects complete[/]");
        }
        else
        {
            console.MarkupLine($"[green]{(unicode ? "✓" : "+")} Analysis complete[/] [grey]{separator} {summary.CompleteProjects}/{result.Projects.Count} projects complete[/]");
        }
        console.WriteLine();
    }

    private static void WriteCount(IAnsiConsole console, string name, int count, string color)
    {
        console.MarkupLine($"  [{color}]{Markup.Escape(name.PadRight(18))} {count}[/]");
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
        console.MarkupLine("[bold]Details[/]");
        if (result.MSBuildInstance is not null)
        {
            console.MarkupLine($"  [grey]MSBuild {result.MSBuildInstance.Version}: {Markup.Escape(result.MSBuildInstance.MSBuildPath)}[/]");
        }

        foreach (ProjectAnalysisResult project in result.Projects)
        {
            if (project.Classification is null)
            {
                continue;
            }

            console.MarkupLine($"  [bold]{Markup.Escape(names[project.ProjectPath])}[/]");
            foreach (DependencyDeclarationClassification declaration in project.Classification.Declarations
                         .OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase))
            {
                (string symbol, string color, string label) = ClassificationStyle(declaration.Classification, unicode);
                string name = FormatDependencyForDisplay(declaration, workingDirectory);
                console.MarkupLine($"    [{color}]{symbol} {label}[/] {Markup.Escape(name)}");
                WriteReasons(console, declaration.Reasons, workingDirectory);
                WriteContexts(console, declaration.Contexts);
                if (declaration.Identity.SourceLine > 0)
                {
                    string sourcePath = declaration.SourceFilePath ??
                        declaration.Identity.CanonicalSourceFilePath;
                    console.MarkupLine($"      [grey]Declared at: {Markup.Escape(FormatPathForDisplay(sourcePath, workingDirectory))}:{declaration.Identity.SourceLine}[/]");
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

        console.MarkupLine("      [grey]Reasons[/]");
        foreach (var group in reasons
                     .GroupBy(reason => (reason.Code, reason.Kind, reason.Message))
                     .OrderBy(group => group.Key.Code)
                     .ThenBy(group => group.Key.Message, StringComparer.Ordinal)
                     .ThenBy(group => group.Key.Kind))
        {
            var reason = group.Key;
            console.MarkupLine($"        [grey]{reason.Code} ({reason.Kind}):[/] {Markup.Escape(reason.Message)}");
            foreach (IGrouping<string, DependencyClassificationEvidence> evidenceGroup in group
                         .SelectMany(item => item.Evidence)
                         .GroupBy(evidence => evidence.Kind, StringComparer.Ordinal)
                         .OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                DependencyClassificationEvidence[] evidence = [.. evidenceGroup
                    .DistinctBy(item => (item.Value, item.Detail))
                    .OrderBy(item => item.Value, StringComparer.Ordinal)
                    .ThenBy(item => item.Detail, StringComparer.Ordinal)];
                console.MarkupLine($"          [grey]{Markup.Escape(evidenceGroup.Key)} evidence ({evidence.Length}):[/]");
                foreach (DependencyClassificationEvidence item in evidence)
                {
                    console.MarkupLine($"            {Markup.Escape(FormatPathForDisplay(item.Value, workingDirectory))}");
                    if (item.Kind == "Diagnostic" && !string.IsNullOrWhiteSpace(item.Detail))
                    {
                        console.MarkupLine($"              {Markup.Escape(item.Detail)}");
                    }
                }
            }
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

        console.MarkupLine("      [grey]Contexts[/]");
        foreach (string context in contexts
                     .Select(FormatContext)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(context => context, StringComparer.Ordinal))
        {
            console.MarkupLine($"        [grey]{Markup.Escape(context)}[/]");
        }
    }

    private static string FormatContext(ContextDependencyClassification context)
    {
        return $"{context.Context.TargetFramework} / {context.Context.Configuration} / " +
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

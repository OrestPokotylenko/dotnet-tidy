using DotnetTidy.Core.Domain.Analysis;
using Spectre.Console;

namespace DotnetTidy.Cli.Reporting;

internal static class ProgressReporter
{
    public static async Task<DependencyAnalysisResult> RunAsync(
        Func<Action<AnalysisProgress>?, CancellationToken, Task<DependencyAnalysisResult>> analyze,
        IAnsiConsole console,
        CancellationToken ct)
    {
        if (!console.Profile.Capabilities.Interactive ||
            !console.Profile.Capabilities.Ansi)
        {
            return await analyze(null, ct).ConfigureAwait(false);
        }

        string version = AnalysisReporter.GetVersion();
        string target = "Resolving target";
        string project = "Preparing analysis";
        int total = 0;
        int currentProject = 0;
        bool unicode = console.Profile.Capabilities.Unicode;

        return await console.Live(new Markup(
                $"[bold]DotnetTidy {Markup.Escape(version)}[/]\n{project}"))
            .AutoClear(true)
            .StartAsync(async context =>
            {
                void Report(AnalysisProgress progress)
                {
                    if (progress.Stage is AnalysisProgressStage.TargetResolved or
                        AnalysisProgressStage.SolutionRead && progress.ProjectPath is not null)
                    {
                        target = Path.GetFileName(progress.ProjectPath);
                    }

                    if (progress.TotalProjects > 0)
                    {
                        total = progress.TotalProjects;
                    }

                    if (progress.Stage == AnalysisProgressStage.ProjectStarted &&
                        progress.ProjectPath is not null)
                    {
                        currentProject = GetCurrentProjectPosition(progress);
                        project = Path.GetFileNameWithoutExtension(progress.ProjectPath);
                    }

                    string heading = total == 0
                        ? Markup.Escape(target)
                        : $"{Markup.Escape(target)} {(unicode ? "·" : "-")} {total} " +
                          (total == 1 ? "project" : "projects");
                    string progressText = currentProject == 0
                        ? project
                        : FormatProgressLine(currentProject, total, project);
                    context.UpdateTarget(new Markup(
                        $"[bold]DotnetTidy {Markup.Escape(version)}[/]\n" +
                        $"{heading}\n\n" +
                        $"[grey]{Markup.Escape(progressText)}[/]"));
                }

                return await analyze(Report, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
    }

    internal static int GetCurrentProjectPosition(AnalysisProgress progress)
    {
        return progress.CompletedProjects + 1;
    }

    internal static string FormatProgressLine(
        int currentProject,
        int totalProjects,
        string project)
    {
        return $"Analyzing project {currentProject}/{totalProjects}: {project}";
    }
}

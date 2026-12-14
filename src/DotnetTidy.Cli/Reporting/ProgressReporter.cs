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
        int completed = 0;
        int total = 0;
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

                    completed = progress.CompletedProjects;
                    if (progress.Stage == AnalysisProgressStage.ProjectStarted &&
                        progress.ProjectPath is not null)
                    {
                        project = Path.GetFileNameWithoutExtension(progress.ProjectPath);
                    }

                    string heading = total == 0
                        ? Markup.Escape(target)
                        : $"{Markup.Escape(target)} {(unicode ? "·" : "-")} {total} " +
                          (total == 1 ? "project" : "projects");
                    context.UpdateTarget(new Markup(
                        $"[bold]DotnetTidy {Markup.Escape(version)}[/]\n" +
                        $"{heading}\n\n" +
                        $"[grey]Analyzing {completed}/{total}: {Markup.Escape(project)}[/]"));
                }

                return await analyze(Report, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
    }
}

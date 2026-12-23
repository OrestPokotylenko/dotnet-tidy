using System.CommandLine;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Core.Domain.Analysis;
using DotnetTidy.Core.Domain.Classification;
using DotnetTidy.Core.Domain.Discovery;
using static DotnetTidy.Cli.Tests.Infrastructure.AnalysisResultTestData;

namespace DotnetTidy.Cli.Tests.Infrastructure;

internal sealed class TidyCommandTestContext : IDisposable
{
    internal string WorkingDirectory
    {
        get;
    } = Path.Combine(
        Path.GetTempPath(),
        "DotnetTidy.Cli.Tests",
        Guid.NewGuid().ToString("N"));

    public TidyCommandTestContext()
    {
        Directory.CreateDirectory(WorkingDirectory);
    }

    public void Dispose()
    {
        if (Directory.Exists(WorkingDirectory))
        {
            Directory.Delete(WorkingDirectory, recursive: true);
        }
    }

    internal Task<CommandResult> InvokeAsync(
        DependencyAnalysisResult result,
        params string[] arguments)
    {
        return InvokeAsync(
            (_, _, _) => Task.FromResult(result),
            showProgress: false,
            arguments);
    }

    internal async Task<CommandResult> InvokeAsync(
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
                WorkingDirectory,
                showProgress)
            .Parse(arguments)
            .InvokeAsync(configuration);

        return new CommandResult(
            exitCode,
            output.ToString(),
            error.ToString());
    }

    internal DependencyAnalysisResult WithDeclaration(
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

    internal DependencyAnalysisResult CreateResult(
        AnalysisCompletion completion,
        DependencyClassification? classification = null)
    {
        string projectPath = Path.Combine(WorkingDirectory, "App.csproj");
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
}

internal sealed record CommandResult(
    int ExitCode,
    string Output,
    string Error);

using System.CommandLine;
using DotnetTidy.Cli.Commands;
using DotnetTidy.Cli.Reporting;

if (args is ["--version"])
{
    Console.WriteLine(AnalysisReporter.GetVersion());
    return 0;
}

return await TidyCommand.Create()
    .Parse(args)
    .InvokeAsync(new InvocationConfiguration
    {
        ProcessTerminationTimeout = TimeSpan.FromSeconds(10)
    });

using System.CommandLine;
using DotnetTidy.Cli.Commands;

return await TidyCommand.Create()
    .Parse(args)
    .InvokeAsync(new InvocationConfiguration
    {
        ProcessTerminationTimeout = TimeSpan.FromSeconds(10)
    });

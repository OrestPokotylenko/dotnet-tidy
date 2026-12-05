using DotnetTidy.Cli.Commands;

return await TidyCommand.Create()
    .Parse(args)
    .InvokeAsync();

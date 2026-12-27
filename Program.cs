using ClipSharp.Cli;

var rootCommand = ClipCommands.BuildRootCommand();
return await rootCommand.Parse(args).InvokeAsync();

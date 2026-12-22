using System.Text;
using PatchSync.CLI.Commands;

Console.OutputEncoding = Encoding.UTF8;

// No arguments in a terminal opens the TUI; otherwise the D13 command surface (CliBuilder).
return await CliBuilder.InvokeAsync(args);

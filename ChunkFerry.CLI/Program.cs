using System.Text;
using ChunkFerry.CLI.Commands;

Console.OutputEncoding = Encoding.UTF8;

// No arguments in a terminal opens the TUI; otherwise the command line (CliBuilder).
return await CliBuilder.InvokeAsync(args);

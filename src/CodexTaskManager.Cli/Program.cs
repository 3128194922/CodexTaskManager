using CodexTaskManager.Core;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) => { args.Cancel = true; stop.Cancel(); };
return await CommandLine.ExecuteAsync(args, stop.Token);

using Salad.Cli;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
return await Application.Invoke(args, Directory.GetCurrentDirectory(), Console.Out, Console.Error, stop.Token);

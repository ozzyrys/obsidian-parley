using Parley.Cli;

using CancellationTokenSource cts = new();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

return await CliRunner.RunAsync(args, Console.Out, Console.Error, cts.Token).ConfigureAwait(false);

using Parley.Cli;

if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
{
    Parley.Pty.Unix.PosixPtyTrampoline.RunIfRequested(args);
}

using CancellationTokenSource cts = new();
var cancelPressCount = 0;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;

    // First Ctrl+C requests cooperative cancellation; a second one force-exits the process in
    // case the cancellation path ever hangs (NIT-CLI-6). 130 = 128 + SIGINT, matching the
    // OperationCanceledException exit code in CliRunner.
    if (Interlocked.Increment(ref cancelPressCount) >= 2)
    {
        Environment.Exit(130);
    }

    cts.Cancel();
};

return await CliRunner.RunAsync(args, Console.Out, Console.Error, cts.Token).ConfigureAwait(false);

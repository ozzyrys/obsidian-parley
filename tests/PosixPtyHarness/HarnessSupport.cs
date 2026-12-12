using System.Diagnostics;
using System.Text;
using Parley.Pty;

namespace PosixPtyHarness;

/// <summary>Per-run harness state: the scratch root and the published parley CLI path (SEC-6b).</summary>
internal sealed record HarnessContext(string WorkRoot, string? ParleyCliPath);

/// <summary>Scenario assertions. Every failure throws with the offending output included so the
/// runner can turn it into a diagnostic FAIL line.</summary>
internal static class Check
{
    public static void That(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    public static void Contains(string haystack, string needle, string message)
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{message} (missing '{needle}'; output: {Truncate(haystack)})");
        }
    }

    public static string Truncate(string value) => value.Length <= 600 ? value : value[..600] + "...";
}

/// <summary>Thread-safe accumulator for PTY output chunks (chunks arrive on the session reader thread).</summary>
internal sealed class StringBuffer
{
    private readonly StringBuilder _builder = new();
    private readonly Lock _lock = new();

    public void Append(ReadOnlyMemory<byte> chunk)
    {
        lock (_lock)
        {
            _builder.Append(Encoding.UTF8.GetString(chunk.Span));
        }
    }

    public override string ToString()
    {
        lock (_lock)
        {
            return _builder.ToString();
        }
    }
}

internal static class Harness
{
    /// <summary>Subscribes to a session's output and returns the child-exit task plus an output
    /// accumulator. The exit task completes after the final output chunk has been delivered.</summary>
    public static (Task<int> Exited, StringBuffer Buffer) Subscribe(IPtySession session)
    {
        var buffer = new StringBuffer();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.SubscribeOutput(
            onOutput: buffer.Append,
            onExited: code => exited.TrySetResult(code),
            out var replaySnapshot);
        buffer.Append(replaySnapshot);
        return (exited.Task, buffer);
    }

    public static PtyManager CreateManager() => new(daemonUrlProvider: () => "http://127.0.0.1:9", daemonToken: "harness-token");

    public static async Task<bool> WaitForConditionAsync(Func<bool> condition, TimeSpan timeout, int pollMilliseconds = 100)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(pollMilliseconds);
        }

        return condition();
    }

    /// <summary>Runs a helper process and returns its trimmed stdout (e.g. readlink on /proc/&lt;pid&gt;/fd/N).</summary>
    public static async Task<string> RunProcessCaptureAsync(string fileName, string argument)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
        var stdout = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return stdout.Trim();
    }
}
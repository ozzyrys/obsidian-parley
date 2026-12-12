using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Parley.Core;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Serialization;

namespace Parley.Cli;

public static class WatchRunner
{
    private const int MaxSeenBatches = 2048;

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CliEnvironmentOptions? options, CancellationToken ct, Action<long>? onConnectedCallback = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        // PumpEventsAsync writes diagnostics concurrently with the consumer loop (and exec-child
        // stderr forwarding), so serialize the writer before threading it down (MIN-CLI-3).
        stderr = TextWriter.Synchronized(stderr);

        string? vaultArg = null;
        var autoClaim = false;
        var explicitJson = false;
        string? execTemplate = null;
        var once = false;
        long? sinceSeq = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--vault":
                    vaultArg = RequireOptionValue(args, ref i, "--vault");
                    break;
                case "--auto-claim":
                    autoClaim = true;
                    break;
                case "--json":
                    explicitJson = true;
                    break;
                case "--exec":
                {
                    var template = RequireOptionValue(args, ref i, "--exec");

                    if (string.IsNullOrWhiteSpace(template))
                    {
                        throw new ParleyValidationException("Option '--exec' requires a non-empty command template.");
                    }

                    execTemplate = template;
                    break;
                }

                case "--once":
                    once = true;
                    break;
                case "--since-seq":
                {
                    var rawSeq = RequireOptionValue(args, ref i, "--since-seq");

                    if (!long.TryParse(rawSeq, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSeq) || parsedSeq < 0)
                    {
                        throw new ParleyValidationException("Option '--since-seq' must be a non-negative integer.");
                    }

                    sinceSeq = parsedSeq;
                    break;
                }

                case "--help":
                case "-h":
                case "help":
                    WriteWatchUsage(stdout);
                    return 0;
                default:
                    throw new ParleyValidationException($"Unknown option '{arg}' for 'parley watch'.");
            }
        }

        var emitJson = explicitJson || execTemplate is null;

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);
        var vaultRoot = ResolveVaultWorkingDirectory(client, vaultId);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var queue = Channel.CreateUnbounded<BatchDispatchedPayload>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });

        var readerTask = PumpEventsAsync(
            client,
            vaultId,
            sinceSeq,
            autoClaim,
            once,
            onConnectedCallback,
            stderr,
            queue.Writer,
            linkedCts.Token);

        var exitCode = 0;

        try
        {
            await foreach (var batch in queue.Reader.ReadAllAsync(linkedCts.Token).ConfigureAwait(false))
            {
                if (emitJson)
                {
                    var ndjson = JsonSerializer.Serialize(batch, ParleyJsonContext.Compact.BatchDispatchedPayload);
                    await stdout.WriteLineAsync(ndjson).ConfigureAwait(false);
                    await stdout.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                }

                if (execTemplate is not null)
                {
                    var childExit = await ExecuteBatchCommandAsync(
                        execTemplate,
                        batch,
                        vaultId,
                        vaultRoot,
                        client,
                        redirectStdoutToStderr: explicitJson,
                        stdout,
                        stderr,
                        linkedCts.Token).ConfigureAwait(false);

                    if (childExit != 0)
                    {
                        await stderr.WriteLineAsync($"watch: exec for {batch.BatchId} exited with code {childExit}").ConfigureAwait(false);
                        await stderr.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                    }

                    if (once)
                    {
                        exitCode = childExit;
                        break;
                    }
                }
                else if (once)
                {
                    exitCode = 0;
                    break;
                }
            }
        }
        finally
        {
            await linkedCts.CancelAsync().ConfigureAwait(false);

            try
            {
                await readerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
            {
                // Expected when consumer stops (e.g. --once or outer cancellation).
            }
        }

        ct.ThrowIfCancellationRequested();
        return exitCode;
    }

    private static async Task PumpEventsAsync(DaemonClient client, string vaultId, long? initialSinceSeq, bool autoClaim, bool once, Action<long>? onConnectedCallback, TextWriter stderr, ChannelWriter<BatchDispatchedPayload> writer, CancellationToken ct)
    {
        HashSet<string> seenSet = new(StringComparer.Ordinal);
        Queue<string> seenOrder = [];
        var helloNotified = false;

        try
        {
            await foreach (var envelope in client.StreamEventsAsync(vaultId, initialSinceSeq, reconnectOnDisconnect: true, ct).ConfigureAwait(false))
            {
                if (string.Equals(envelope.Event, "hello", StringComparison.Ordinal))
                {
                    if (!helloNotified)
                    {
                        helloNotified = true;
                        onConnectedCallback?.Invoke(envelope.Seq);
                    }

                    continue;
                }

                if (!string.Equals(envelope.Event, "batch.dispatched", StringComparison.Ordinal))
                {
                    continue;
                }

                var payload = await ResolveBatchPayloadAsync(client, vaultId, envelope, stderr, ct).ConfigureAwait(false);

                if (payload is null)
                {
                    continue;
                }

                if (!seenSet.Add(payload.BatchId))
                {
                    continue;
                }

                seenOrder.Enqueue(payload.BatchId);

                while (seenOrder.Count > MaxSeenBatches)
                {
                    var oldest = seenOrder.Dequeue();
                    seenSet.Remove(oldest);
                }

                if (autoClaim && !string.IsNullOrWhiteSpace(payload.TargetPtySessionId))
                {
                    continue;
                }

                await writer.WriteAsync(payload, ct).ConfigureAwait(false);

                if (once)
                {
                    break;
                }
            }

            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
            throw;
        }
    }

    private static async Task<BatchDispatchedPayload?> ResolveBatchPayloadAsync(DaemonClient client, string vaultId, DomainEventEnvelope envelope, TextWriter stderr, CancellationToken ct)
    {
        if (envelope.Payload is { ValueKind: JsonValueKind.Object } payloadElement)
        {
            var parsed = payloadElement.Deserialize(ParleyJsonContext.Default.BatchDispatchedPayload);

            if (parsed is not null)
            {
                return parsed;
            }
        }

        if (string.IsNullOrWhiteSpace(envelope.BatchId))
        {
            return null;
        }

        ReviewBatchManifest manifest;
        try
        {
            manifest = await client.GetBatchAsync(vaultId, envelope.BatchId, contextLines: 0, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The batch may have been pruned between dispatch and replay — skip it instead of
            // faulting the whole event pump.
            await stderr.WriteLineAsync($"watch: skipping batch {envelope.BatchId}: manifest unavailable ({ex.Message})").ConfigureAwait(false);
            await stderr.FlushAsync().ConfigureAwait(false);
            return null;
        }

        return new()
        {
            BatchId = manifest.BatchId,
            VaultId = manifest.VaultId,
            TargetPtySessionId = manifest.TargetPtySessionId,
            ThreadCount = manifest.Items.Count,
            ThreadIds = [.. manifest.Items.Select(static i => i.ThreadId)],
            Files = [.. manifest.Items.Select(static i => i.FilePath).Distinct(StringComparer.Ordinal)],
            CreatedAtUtc = manifest.CreatedAtUtc
        };
    }

    private static async Task<int> ExecuteBatchCommandAsync(string commandTemplate, BatchDispatchedPayload batch, string vaultId, string workingDirectory, DaemonClient client, bool redirectStdoutToStderr, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        ParleyPaths.ValidateIdentifier(batch.BatchId, "batch_id");
        var command = commandTemplate.Replace("{batch_id}", batch.BatchId, StringComparison.Ordinal);

        var psi = CreateShellProcessStartInfo(command, workingDirectory);
        psi.Environment["PARLEY_BATCH_ID"] = batch.BatchId;
        psi.Environment["PARLEY_VAULT_ID"] = vaultId;
        var endpoint = client.Snapshot;
        psi.Environment["PARLEY_DAEMON_URL"] = endpoint.BaseUri.ToString().TrimEnd('/');
        psi.Environment["PARLEY_DAEMON_TOKEN"] = endpoint.BearerToken;

        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var currentPath = Environment.GetEnvironmentVariable("PATH");
        psi.Environment["PATH"] = string.IsNullOrEmpty(currentPath)
            ? baseDir
            : string.Concat(baseDir, Path.PathSeparator, currentPath);

        using var process = new Process { StartInfo = psi };

        if (!process.Start())
        {
            throw new ParleyException($"Failed to start '--exec' command for batch '{batch.BatchId}'.", "exec_spawn_failed");
        }

        var stdoutTarget = redirectStdoutToStderr ? stderr : stdout;
        var stdoutTask = ForwardStreamAsync(process.StandardOutput, stdoutTarget, ct);
        var stderrTask = ForwardStreamAsync(process.StandardError, stderr, ct);

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static ProcessStartInfo CreateShellProcessStartInfo(string command, string workingDirectory)
    {
        ProcessStartInfo psi = new()
        {
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Directory.GetCurrentDirectory(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (OperatingSystem.IsWindows())
        {
            var pwshPath = FindExecutableOnPath("pwsh.exe") ?? FindExecutableOnPath("pwsh");

            if (pwshPath is not null)
            {
                psi.FileName = pwshPath;
                psi.ArgumentList.Add("-NoLogo");
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-Command");
                psi.ArgumentList.Add(command);
            }
            else
            {
                var comSpec = Environment.GetEnvironmentVariable("ComSpec");
                psi.FileName = !string.IsNullOrWhiteSpace(comSpec) && File.Exists(comSpec)
                    ? comSpec
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                psi.Arguments = $"/d /s /c \"{command}\"";
            }
        }
        else
        {
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }

        return psi;
    }

    private static string? FindExecutableOnPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");

        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');

            if (dir.Length == 0)
            {
                continue;
            }

            try
            {
                var candidate = Path.Combine(dir, fileName);

                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignore malformed PATH segments.
            }
        }

        return null;
    }

    private static async Task ForwardStreamAsync(StreamReader reader, TextWriter writer, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);

                if (line is null)
                {
                    break;
                }

                await writer.WriteLineAsync(line).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown in progress — the consumer tears everything down.
        }
        catch (IOException)
        {
            // Broken pipe: the consumer closed its stdout/stderr (e.g. watch output piped into a
            // process that already exited). The child command ran to completion; don't fail over it.
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort process cleanup on cancellation.
        }
    }

    private static string ResolveVaultWorkingDirectory(DaemonClient client, string vaultId)
    {
        var registryPath = ParleyPaths.GetVaultRegistryPath(client.AppDataRoot);

        if (File.Exists(registryPath))
        {
            try
            {
                using FileStream fs = new(registryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var registry = JsonSerializer.Deserialize(fs, ParleyJsonContext.Default.VaultRegistryDocument);
                var match = registry?.Vaults.FirstOrDefault(v => string.Equals(v.VaultId, vaultId, StringComparison.Ordinal));

                if (match is not null && Directory.Exists(match.CanonicalPath))
                {
                    return match.CanonicalPath;
                }
            }
            catch
            {
                // Fall back to client.WorkingDirectory.
            }
        }

        return client.WorkingDirectory;
    }

    private static string RequireOptionValue(string[] args, ref int index, string optionName)
    {
        if (index + 1 >= args.Length)
        {
            throw new ParleyValidationException($"Option '{optionName}' requires a value.");
        }

        index++;
        return args[index];
    }

    private static void WriteWatchUsage(TextWriter writer)
        => writer.WriteLine("Usage: parley watch [--vault <id-or-path>] [--auto-claim] [--json] [--exec <command-template>] [--once] [--since-seq <seq>]");
}

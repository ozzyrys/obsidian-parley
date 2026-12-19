using System.Globalization;
using System.Text;
using System.Text.Json;
using Parley.Cli.Mcp;
using Parley.Core;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Serialization;
using Parley.Core.Skills;
using Parley.Server;
using Parley.Server.Models;

namespace Parley.Cli;

public static class CliRunner
{
    public static Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct)
        => RunAsync(args, stdout, stderr, options: null, ct);

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CliEnvironmentOptions? options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        try
        {
            if (args.Length == 0 || IsHelpFlag(args[0]))
            {
                WriteUsage(stdout);

                return 0;
            }

            var topVerb = args[0];

            return topVerb switch
            {
                "serve" => await RunServeAsync(args.AsSpan(1).ToArray(), options, ct).ConfigureAwait(false),
                "batch" => await RunBatchAsync(args.AsSpan(1).ToArray(), stdout, options, ct).ConfigureAwait(false),
                "thread" => await RunThreadAsync(args.AsSpan(1).ToArray(), stdout, options, ct).ConfigureAwait(false),
                "skill" => await RunSkillAsync(args.AsSpan(1).ToArray(), stdout, options, ct).ConfigureAwait(false),
                "watch" => await WatchRunner.RunAsync(args.AsSpan(1).ToArray(), stdout, stderr, options, ct).ConfigureAwait(false),
                "mcp" => await ParleyMcpServer.RunCliAsync(args.AsSpan(1).ToArray(), stderr, options, ct).ConfigureAwait(false),
                "pty-cpset" => RunPtyCpSet(),
                _ => FailUsage(stderr, $"Unknown command '{topVerb}'. Run 'parley --help' for usage.")
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 130;
        }
        catch (ParleyValidationException pex)
        {
            // Usage/input errors share exit code 2 with FailUsage (NIT-CLI-2), so scripts
            // keying on exit status get one unambiguous semantics.
            await stderr.WriteLineAsync($"error [{pex.Code}]: {pex.Message}").ConfigureAwait(false);
            return 2;
        }
        catch (ParleyException pex)
        {
            await stderr.WriteLineAsync($"error [{pex.Code}]: {pex.Message}").ConfigureAwait(false);
            return 1;
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"error: {ex.Message}").ConfigureAwait(false);

            return 1;
        }
    }

    /// <summary>
    /// Internal: force UTF-8 (code page 65001) code pages on the console this process is
    /// attached to. Spawned by Parley.Pty into a fresh pseudoconsole before the agent
    /// starts, because SetConsoleOutputCP rejects pseudoconsole handles from the parent.
    /// Must stay silent and fast; failures degrade to default code page behavior.
    /// </summary>
    private static int RunPtyCpSet()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        PtyCpSetNative.SetConsoleCp(65001);

        var hOut = PtyCpSetNative.GetStdHandle(-11); // STD_OUTPUT_HANDLE
        if (hOut != IntPtr.Zero && hOut != new IntPtr(-1))
        {
            PtyCpSetNative.SetConsoleOutputCp(hOut, 65001);
        }

        return 0;
    }

    private static async Task<int> RunServeAsync(string[] args, CliEnvironmentOptions? options, CancellationToken ct)
    {
        var idleTimeoutSec = 60;
        var appDataDir = options?.AppDataRoot;
        var detached = false;
        var lifecycle = Lifecycle.Persistent;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--idle-timeout":
                {
                    var val = RequireOptionValue(args, ref i, "--idle-timeout");

                    if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out idleTimeoutSec) || idleTimeoutSec < 0)
                    {
                        throw new ParleyValidationException("Option '--idle-timeout' requires a non-negative integer in seconds.");
                    }

                    break;
                }

                case "--app-data":
                    appDataDir = RequireOptionValue(args, ref i, "--app-data");
                    break;

                case "--detached":
                    detached = true;
                    break;

                case "--lifecycle":
                {
                    var val = RequireOptionValue(args, ref i, "--lifecycle");

                    if (!LifecycleParsing.TryParse(val, out lifecycle))
                    {
                        throw new ParleyValidationException($"Option '--lifecycle' requires one of: {LifecycleParsing.ValidValues}.");
                    }

                    break;
                }

                default:
                    throw new ParleyValidationException($"Unknown option '{arg}' for 'parley serve'.");
            }
        }

        // SEC-6b: a detached daemon must not hold the spawner's stdio pipes — reopen /dev/null onto
        // fds 0, 1, 2 so later writes can't EPIPE/SIGPIPE once the spawner exits, and so clients
        // reading the spawner's stdout aren't stalled by the daemon holding the pipe write-end.
        if (detached && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            PosixStdioNative.ReopenStdioToDevNull();
        }

        var resolvedAppData = ParleyPaths.ResolveAppDataRoot(appDataDir);
        var idleTimeout = idleTimeoutSec == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(idleTimeoutSec);

        ParleyServerOptions serverOptions = new(
            AppDataRoot: resolvedAppData,
            Port: 0,
            FixedToken: null,
            IdleTimeout: idleTimeout,
            AutoInstallSkills: true,
            LifecycleMode: lifecycle);

        await using var server = ParleyServerApp.Create(serverOptions);
        await server.RunUntilStoppedAsync(ct).ConfigureAwait(false);

        return 0;
    }

    private static async Task<int> RunSkillAsync(string[] args, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        if (args.Length == 0)
        {
            throw new ParleyValidationException("Missing subcommand for 'parley skill' (expected: status, install, remove).");
        }

        var subVerb = args[0];
        var asJson = false;
        string? vaultArg = null;

        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];

            if (arg == "--json")
            {
                asJson = true;
            }
            else if (arg == "--vault")
            {
                vaultArg = RequireOptionValue(args, ref i, "--vault");
            }
            else
            {
                throw new ParleyValidationException($"Unknown option '{arg}' for 'parley skill {subVerb}'.");
            }
        }

        var workingDir = !string.IsNullOrWhiteSpace(options?.WorkingDirectory)
            ? options.WorkingDirectory
            : Directory.GetCurrentDirectory();
        var envVaultRoot = Environment.GetEnvironmentVariable("PARLEY_VAULT_ROOT");
        var resolvedVaultRoot = !string.IsNullOrWhiteSpace(vaultArg)
            ? Path.GetFullPath(vaultArg, workingDir)
            : !string.IsNullOrWhiteSpace(options?.VaultRoot)
                ? Path.GetFullPath(options.VaultRoot, workingDir)
                : !string.IsNullOrWhiteSpace(envVaultRoot)
                    ? Path.GetFullPath(envVaultRoot, workingDir)
                    : Path.GetFullPath(workingDir);

        AgentSkillInstaller installer = new(ParleyServerApp.GetBinaryVersion(), resolvedVaultRoot);
        var status = subVerb switch
        {
            "status" => installer.GetStatus(),
            "install" => await installer.InstallOrUpdateAsync(ct).ConfigureAwait(false),
            "remove" => await installer.RemoveAllAsync(ct).ConfigureAwait(false),
            _ => throw new ParleyValidationException($"Unknown subcommand 'parley skill {subVerb}'.")
        };

        if (asJson)
        {
            var json = JsonSerializer.Serialize(status, ParleyJsonContext.Default.SkillInstallStatusDto);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
        }
        else
        {
            foreach (var target in status.Targets)
            {
                var state = !target.Installed ? "missing" : target.UpToDate ? "up-to-date" : $"stale ({target.InstalledVersion})";
                await stdout.WriteLineAsync($"[{state}] {target.Agent}: {target.Path}").ConfigureAwait(false);
            }
        }

        return 0;
    }

    private static async Task<int> RunBatchAsync(string[] args, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        if (args.Length == 0 || !string.Equals(args[0], "get", StringComparison.Ordinal))
        {
            throw new ParleyValidationException("Usage: parley batch get <batch-id> [--context-lines <N>] [--vault <id-or-path>] [--json]");
        }

        string? batchId = null;
        var contextLines = 8;
        string? vaultArg = null;
        var asJson = false;

        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--context-lines":
                {
                    var val = RequireOptionValue(args, ref i, "--context-lines");

                    if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out contextLines) || contextLines < 0 || contextLines > 200)
                    {
                        throw new ParleyValidationException("Option '--context-lines' must be an integer between 0 and 200.");
                    }

                    break;
                }

                case "--vault":
                    vaultArg = RequireOptionValue(args, ref i, "--vault");
                    break;

                case "--json":
                    asJson = true;
                    break;

                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ParleyValidationException($"Unknown option '{arg}' for 'parley batch get'.");
                    }

                    if (batchId is not null)
                    {
                        throw new ParleyValidationException($"Unexpected positional argument '{arg}'.");
                    }

                    batchId = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(batchId))
        {
            throw new ParleyValidationException("Missing required <batch-id> argument for 'parley batch get'.");
        }

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);
        var manifest = await client.GetBatchAsync(vaultId, batchId, contextLines, ct).ConfigureAwait(false);

        if (asJson)
        {
            var json = JsonSerializer.Serialize(manifest, ParleyJsonContext.Default.ReviewBatchManifest);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
        }
        else
        {
            CliTextFormatter.WriteBatch(manifest, stdout);
        }

        return 0;
    }

    private static Task<int> RunThreadAsync(string[] args, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        if (args.Length == 0)
        {
            throw new ParleyValidationException("Missing subcommand for 'parley thread' (expected: list, get, reply, suggest, resolve, reopen, add, tag, delete).");
        }

        var subVerb = args[0];
        var subArgs = args.AsSpan(1).ToArray();

        return subVerb switch
        {
            "list" => RunThreadListAsync(subArgs, stdout, options, ct),
            "get" => RunThreadGetAsync(subArgs, stdout, options, ct),
            "reply" => RunThreadReplyAsync(subArgs, stdout, options, ct),
            "suggest" => RunThreadSuggestAsync(subArgs, stdout, options, ct),
            "resolve" => RunThreadResolveAsync(subArgs, resolved: true, stdout, options, ct),
            "reopen" => RunThreadResolveAsync(subArgs, resolved: false, stdout, options, ct),
            "add" => RunThreadAddAsync(subArgs, stdout, options, ct),
            "tag" => RunThreadTagAsync(subArgs, stdout, options, ct),
            "delete" => RunThreadDeleteAsync(subArgs, stdout, options, ct),
            _ => throw new ParleyValidationException($"Unknown subcommand 'parley thread {subVerb}'.")
        };
    }

    private static async Task<int> RunThreadListAsync(string[] args, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        string? file = null;
        string? status = null;
        var pending = false;
        string? vaultArg = null;
        var asJson = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--file":
                    file = RequireOptionValue(args, ref i, "--file");
                    break;
                case "--status":
                    status = RequireOptionValue(args, ref i, "--status");
                    break;
                case "--pending":
                    pending = true;
                    break;
                case "--vault":
                    vaultArg = RequireOptionValue(args, ref i, "--vault");
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    throw new ParleyValidationException($"Unknown option '{arg}' for 'parley thread list'.");
            }
        }

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);
        var threads = await client.ListThreadsAsync(vaultId, file, status, pending, ct).ConfigureAwait(false);

        if (asJson)
        {
            var json = JsonSerializer.Serialize(threads, ParleyJsonContext.Default.IReadOnlyListThreadSummaryDto);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
        }
        else
        {
            CliTextFormatter.WriteThreadList(threads, stdout);
        }

        return 0;
    }

    private static async Task<int> RunThreadGetAsync(string[] args, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        string? threadId = null;
        string? vaultArg = null;
        var contextLines = 12;
        var asJson = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--context-lines":
                    var rawCtx = RequireOptionValue(args, ref i, "--context-lines");

                    if (!int.TryParse(rawCtx, NumberStyles.Integer, CultureInfo.InvariantCulture, out contextLines) || contextLines < 0 || contextLines > 200)
                    {
                        throw new ParleyValidationException($"Invalid --context-lines value '{rawCtx}'.");
                    }

                    break;
                case "--vault":
                    vaultArg = RequireOptionValue(args, ref i, "--vault");
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ParleyValidationException($"Unknown option '{arg}' for 'parley thread get'.");
                    }

                    if (threadId is not null)
                    {
                        throw new ParleyValidationException($"Unexpected positional argument '{arg}'.");
                    }

                    threadId = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new ParleyValidationException("Missing required <thread-id> argument for 'parley thread get'.");
        }

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);
        var summary = await client.GetThreadAsync(vaultId, threadId, contextLines, ct).ConfigureAwait(false);

        if (asJson)
        {
            var json = JsonSerializer.Serialize(summary, ParleyJsonContext.Default.ThreadSummaryDto);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
        }
        else
        {
            CliTextFormatter.WriteThreadSummary(summary, stdout);
        }

        return 0;
    }

    private static async Task<int> RunThreadDeleteAsync(string[] args, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        string? threadId = null;
        string? vaultArg = null;
        var asJson = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--vault":
                    vaultArg = RequireOptionValue(args, ref i, "--vault");
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ParleyValidationException($"Unknown option '{arg}' for 'parley thread delete'.");
                    }

                    if (threadId is not null)
                    {
                        throw new ParleyValidationException($"Unexpected positional argument '{arg}'.");
                    }

                    threadId = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new ParleyValidationException("Missing required <thread-id> argument for 'parley thread delete'.");
        }

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);
        await client.DeleteThreadAsync(vaultId, threadId, ct).ConfigureAwait(false);

        if (asJson)
        {
            await stdout.WriteLineAsync("{\"ok\":true}").ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Deleted thread {threadId}.").ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> RunThreadReplyAsync(string[] args, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        string? threadId = null;
        string? body = null;
        string? bodyFile = null;
        var readStdin = false;
        var author = "agent";
        string? vaultArg = null;
        var asJson = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--body":
                    body = RequireOptionValue(args, ref i, "--body");
                    break;
                case "--body-file":
                    bodyFile = RequireOptionValue(args, ref i, "--body-file");
                    break;
                case "--stdin":
                    readStdin = true;
                    break;
                case "--author":
                    author = RequireOptionValue(args, ref i, "--author");
                    break;
                case "--vault":
                    vaultArg = RequireOptionValue(args, ref i, "--vault");
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ParleyValidationException($"Unknown option '{arg}' for 'parley thread reply'.");
                    }

                    if (threadId is not null)
                    {
                        throw new ParleyValidationException($"Unexpected positional argument '{arg}'.");
                    }

                    threadId = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new ParleyValidationException("Missing required <thread-id> argument for 'parley thread reply'.");
        }

        var resolvedBody = await ResolveInputTextAsync(
            body,
            bodyFile,
            readStdin,
            options?.Stdin,
            "reply body (--body, --body-file, or --stdin)",
            ct).ConfigureAwait(false);

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);

        AddCommentRequest request = new()
        {
            AuthorRole = AuthorRole.Agent,
            AuthorName = author,
            Body = resolvedBody,
            PendingState = PendingState.Idle
        };

        var updated = await client.AddCommentAsync(vaultId, threadId, request, ct).ConfigureAwait(false);

        if (asJson)
        {
            var json = JsonSerializer.Serialize(updated, ParleyJsonContext.Default.ThreadSummaryDto);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Replied to thread {updated.Thread.Id} ({updated.FilePath}).").ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> RunThreadSuggestAsync(string[] args, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        string? threadId = null;
        string? replace = null;
        string? replaceFile = null;
        var readStdin = false;
        string? body = null;
        var author = "agent";
        string? vaultArg = null;
        var asJson = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--replace":
                    replace = RequireOptionValue(args, ref i, "--replace");
                    break;
                case "--replace-file":
                    replaceFile = RequireOptionValue(args, ref i, "--replace-file");
                    break;
                case "--stdin":
                    readStdin = true;
                    break;
                case "--body":
                    body = RequireOptionValue(args, ref i, "--body");
                    break;
                case "--author":
                    author = RequireOptionValue(args, ref i, "--author");
                    break;
                case "--vault":
                    vaultArg = RequireOptionValue(args, ref i, "--vault");
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ParleyValidationException($"Unknown option '{arg}' for 'parley thread suggest'.");
                    }

                    if (threadId is not null)
                    {
                        throw new ParleyValidationException($"Unexpected positional argument '{arg}'.");
                    }

                    threadId = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new ParleyValidationException("Missing required <thread-id> argument for 'parley thread suggest'.");
        }

        var resolvedReplacement = await ResolveInputTextAsync(
            replace,
            replaceFile,
            readStdin,
            options?.Stdin,
            "replacement text (--replace, --replace-file, or --stdin)",
            ct,
            preserveWhitespace: true).ConfigureAwait(false);

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);

        AddSuggestionRequest request = new()
        {
            AuthorName = author,
            ReplacementText = resolvedReplacement,
            Body = body
        };

        var updated = await client.AddSuggestionAsync(vaultId, threadId, request, ct).ConfigureAwait(false);

        if (asJson)
        {
            var json = JsonSerializer.Serialize(updated, ParleyJsonContext.Default.ThreadSummaryDto);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
        }
        else
        {
            var sugId = updated.Thread.Suggestion?.Id ?? "sug";
            await stdout.WriteLineAsync($"Added suggestion {sugId} on thread {updated.Thread.Id} ({updated.FilePath}).").ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> RunThreadResolveAsync(string[] args, bool resolved, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        var verbName = resolved ? "resolve" : "reopen";
        string? threadId = null;
        string? body = null;
        var author = "agent";
        string? vaultArg = null;
        var asJson = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--body":
                    body = RequireOptionValue(args, ref i, "--body");
                    break;
                case "--author":
                    author = RequireOptionValue(args, ref i, "--author");
                    break;
                case "--vault":
                    vaultArg = RequireOptionValue(args, ref i, "--vault");
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ParleyValidationException($"Unknown option '{arg}' for 'parley thread {verbName}'.");
                    }

                    if (threadId is not null)
                    {
                        throw new ParleyValidationException($"Unexpected positional argument '{arg}'.");
                    }

                    threadId = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new ParleyValidationException($"Missing required <thread-id> argument for 'parley thread {verbName}'.");
        }

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);

        ResolveThreadRequest request = new()
        {
            Resolved = resolved,
            AuthorRole = AuthorRole.Agent,
            AuthorName = author,
            ClosingBody = body
        };

        var updated = await client.ResolveThreadAsync(vaultId, threadId, request, ct).ConfigureAwait(false);

        if (asJson)
        {
            var json = JsonSerializer.Serialize(updated, ParleyJsonContext.Default.ThreadSummaryDto);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
        }
        else
        {
            var stateWord = resolved ? "Resolved" : "Reopened";
            await stdout.WriteLineAsync($"{stateWord} thread {updated.Thread.Id} ({updated.FilePath}).").ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> RunThreadAddAsync(string[] args, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        string? filePath = null;
        string? quote = null;
        string? prefix = null;
        string? suffix = null;
        int? lineHint = null;
        string? elementsRaw = null;
        string? regionRaw = null;
        string? body = null;
        string? bodyFile = null;
        var readStdin = false;
        string? suggest = null;
        string? tagsRaw = null;
        var author = "agent";
        string? vaultArg = null;
        var asJson = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--file":
                    filePath = RequireOptionValue(args, ref i, "--file");
                    break;
                case "--quote":
                    quote = RequireOptionValue(args, ref i, "--quote");
                    break;
                case "--prefix":
                    prefix = RequireOptionValue(args, ref i, "--prefix");
                    break;
                case "--suffix":
                    suffix = RequireOptionValue(args, ref i, "--suffix");
                    break;
                case "--line":
                {
                    var val = RequireOptionValue(args, ref i, "--line");

                    if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLine) || parsedLine < 1)
                    {
                        throw new ParleyValidationException("Option '--line' must be a positive 1-based line number.");
                    }

                    lineHint = parsedLine;
                    break;
                }

                case "--elements":
                    elementsRaw = RequireOptionValue(args, ref i, "--elements");
                    break;
                case "--region":
                    regionRaw = RequireOptionValue(args, ref i, "--region");
                    break;
                case "--body":
                    body = RequireOptionValue(args, ref i, "--body");
                    break;
                case "--body-file":
                    bodyFile = RequireOptionValue(args, ref i, "--body-file");
                    break;
                case "--stdin":
                    readStdin = true;
                    break;
                case "--suggest":
                    suggest = RequireOptionValue(args, ref i, "--suggest");
                    break;
                case "--tags":
                    tagsRaw = RequireOptionValue(args, ref i, "--tags");
                    break;
                case "--author":
                    author = RequireOptionValue(args, ref i, "--author");
                    break;
                case "--vault":
                    vaultArg = RequireOptionValue(args, ref i, "--vault");
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    throw new ParleyValidationException($"Unknown option '{arg}' for 'parley thread add'.");
            }
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ParleyValidationException("Option '--file <relpath>' is required for 'parley thread add'.");
        }

        if (!string.IsNullOrWhiteSpace(elementsRaw) && !string.IsNullOrWhiteSpace(regionRaw))
        {
            throw new ParleyValidationException("Options '--elements' and '--region' are mutually exclusive; specify at most one anchor source.");
        }

        var resolvedBody = await ResolveInputTextAsync(body, bodyFile, readStdin, options?.Stdin, "comment body (--body, --body-file, or --stdin)", ct).ConfigureAwait(false);

        ThreadAnchor? explicitAnchor = null;

        if (!string.IsNullOrWhiteSpace(elementsRaw))
        {
            var ids = elementsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (ids.Length == 0)
            {
                throw new ParleyValidationException("Option '--elements' requires at least one element ID.");
            }

            explicitAnchor = new ExcalidrawElementsAnchor
            {
                Status = AnchorStatus.Attached,
                ElementIds = ids,
                FallbackBounds = new() { X = 0, Y = 0, W = 0, H = 0 }
            };
        }
        else if (!string.IsNullOrWhiteSpace(regionRaw))
        {
            var parts = regionRaw.Split(',', StringSplitOptions.TrimEntries);

            if (parts.Length != 4 ||
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ||
                !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var h))
            {
                throw new ParleyValidationException("Option '--region' expects normalized 'x,y,w,h' coordinates.");
            }

            explicitAnchor = new ImageRegionAnchor
            {
                Status = AnchorStatus.Attached,
                X = x,
                Y = y,
                W = w,
                H = h
            };
        }

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);

        CreateThreadRequest request = new()
        {
            FilePath = filePath,
            Anchor = explicitAnchor,
            Quote = quote,
            Prefix = prefix,
            Suffix = suffix,
            LineHint = lineHint,
            AuthorRole = AuthorRole.Agent,
            AuthorName = author,
            Body = resolvedBody,
            PendingState = PendingState.Idle,
            SuggestedReplacement = suggest,
            Tags = tagsRaw is null
                ? Array.Empty<string>()
                : tagsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        };

        var created = await client.CreateThreadAsync(vaultId, request, ct).ConfigureAwait(false);

        if (asJson)
        {
            var json = JsonSerializer.Serialize(created, ParleyJsonContext.Default.ThreadSummaryDto);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Created thread {created.Thread.Id} on {created.FilePath}.").ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> RunThreadTagAsync(string[] args, TextWriter stdout, CliEnvironmentOptions? options, CancellationToken ct)
    {
        string? threadId = null;
        string? tagsRaw = null;
        var tagsProvided = false;
        string? vaultArg = null;
        var asJson = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            switch (arg)
            {
                case "--tags":
                    tagsRaw = RequireOptionValue(args, ref i, "--tags");
                    tagsProvided = true;
                    break;
                case "--vault":
                    vaultArg = RequireOptionValue(args, ref i, "--vault");
                    break;
                case "--json":
                    asJson = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        throw new ParleyValidationException($"Unknown option '{arg}' for 'parley thread tag'.");
                    }

                    if (threadId is not null)
                    {
                        throw new ParleyValidationException($"Unexpected positional argument '{arg}'.");
                    }

                    threadId = arg;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new ParleyValidationException("Missing required <thread-id> argument for 'parley thread tag'.");
        }

        if (!tagsProvided)
        {
            throw new ParleyValidationException("Option '--tags <tag1,tag2>' is required for 'parley thread tag' (use '--tags \"\"' to clear tags).");
        }

        var tags = tagsRaw!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        using var client = await DaemonClient.ConnectAsync(options, ct).ConfigureAwait(false);
        var vaultId = await client.ResolveVaultIdAsync(vaultArg, ct).ConfigureAwait(false);

        var updated = await client.SetThreadTagsAsync(vaultId, threadId, tags, ct).ConfigureAwait(false);

        if (asJson)
        {
            var json = JsonSerializer.Serialize(updated, ParleyJsonContext.Default.ThreadSummaryDto);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteLineAsync($"Set tags on thread {updated.Thread.Id} ({updated.FilePath}).").ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<string> ResolveInputTextAsync(string? inlineValue, string? filePath, bool useStdin, TextReader? overrideStdin, string label, CancellationToken ct, bool preserveWhitespace = false)
    {
        var sources = (inlineValue is not null ? 1 : 0) +
                      (!string.IsNullOrWhiteSpace(filePath) ? 1 : 0) +
                      (useStdin ? 1 : 0);

        if (sources == 0)
        {
            throw new ParleyValidationException($"Missing {label}.");
        }

        if (sources > 1)
        {
            throw new ParleyValidationException($"Specify only one input source for {label}.");
        }

        string raw;

        if (inlineValue is not null)
        {
            raw = inlineValue;
        }
        else if (!string.IsNullOrWhiteSpace(filePath))
        {
            if (!File.Exists(filePath))
            {
                throw new ParleyNotFoundException($"Input file '{filePath}' does not exist.");
            }

            raw = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);

            // Editor-written files almost always end in a newline; strip exactly one so
            // --replace-file/--body-file behave like --stdin (MIN-CLI-4).
            if (preserveWhitespace)
            {
                raw = StripOneTrailingNewline(raw);
            }
        }
        else
        {
            if (overrideStdin is not null)
            {
                raw = await overrideStdin.ReadToEndAsync(ct).ConfigureAwait(false);
            }
            else
            {
                // Explicit UTF-8: Console.In decodes with the console code page, which corrupts non-ASCII input.
                using var stdinStream = Console.OpenStandardInput();
                using var stdinBuffer = new MemoryStream();
                await stdinStream.CopyToAsync(stdinBuffer, ct).ConfigureAwait(false);
                raw = Encoding.UTF8.GetString(stdinBuffer.ToArray());
            }

            if (preserveWhitespace)
            {
                raw = StripOneTrailingNewline(raw);
            }
        }

        if (!preserveWhitespace)
        {
            raw = raw.Trim();

            if (raw.Length == 0)
            {
                throw new ParleyValidationException($"Provided {label} cannot be empty.");
            }
        }

        return raw;
    }

    private static string StripOneTrailingNewline(string text)
    {
        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            return text[..^2];
        }

        if (text.EndsWith('\n'))
        {
            return text[..^1];
        }

        return text;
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

    private static bool IsHelpFlag(string arg)
        => string.Equals(arg, "--help", StringComparison.Ordinal) ||
           string.Equals(arg, "-h", StringComparison.Ordinal) ||
           string.Equals(arg, "help", StringComparison.Ordinal);

    private static int FailUsage(TextWriter stderr, string message)
    {
        stderr.WriteLine($"error [usage]: {message}");
        return 2;
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.WriteLine("parley — Obsidian Vault Review Daemon & Agent CLI");
        writer.WriteLine();
        writer.WriteLine("Commands:");
        writer.WriteLine("  parley serve [--idle-timeout <sec>] [--lifecycle kill|drain|persistent] [--app-data <dir>] [--detached]");
        writer.WriteLine("  parley batch get <batch-id> [--context-lines <N>] [--vault <id-or-path>] [--json]");
        writer.WriteLine("  parley thread list [--file <relpath>] [--status open|resolved|all] [--pending] [--vault <id-or-path>] [--json]");
        writer.WriteLine("  parley thread get <thread-id> [--vault <id-or-path>] [--json]");
        writer.WriteLine("  parley thread reply <thread-id> [--body <text> | --body-file <path> | --stdin] [--author <name>] [--json]");
        writer.WriteLine("  parley thread suggest <thread-id> [--replace <text> | --replace-file <path> | --stdin] [--body <rationale>] [--author <name>] [--json]");
        writer.WriteLine("  parley thread resolve <thread-id> [--body <closing-note>] [--json]");
        writer.WriteLine("  parley thread reopen <thread-id> [--json]");
        writer.WriteLine("  parley thread add --file <relpath> [--quote <str>] [--prefix <str>] [--suffix <str>] [--line <int>] [--elements <id1,id2>] [--region <x,y,w,h>] [--body <text> | --body-file <path> | --stdin] [--suggest <replacement>] [--tags <tag1,tag2>] [--author <name>] [--json]");
        writer.WriteLine("  parley thread tag <thread-id> --tags <tag1,tag2> [--vault <id-or-path>] [--json]");
        writer.WriteLine("  parley watch [--vault <id-or-path>] [--auto-claim] [--json] [--exec <command-template>] [--once] [--since-seq <seq>]");
        writer.WriteLine("  parley mcp [--vault <id-or-path>]");
        writer.WriteLine("  parley skill status|install|remove [--vault <path>] [--json]");
    }
}

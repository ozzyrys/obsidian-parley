using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Parley.Core;
using Parley.Core.Models;
using Parley.Core.Paths;
using Parley.Core.Serialization;
using Parley.Core.Services;
using Parley.Core.Skills;
using Parley.Core.Watching;
using Parley.Pty;
using Parley.Server.Events;
using Parley.Server.Models;
using Parley.Server.Pty;
using Parley.Server.Runtime;
using Parley.Server.Security;

namespace Parley.Server;

public sealed class ParleyServerApp(WebApplication app, RuntimeLockManager lockManager, DomainEventHub eventHub, ServerLifecycleState lifecycleState, IParleyWorkspaceService workspaceService, IPtyManager ptyManager, string bearerToken, bool ownsWorkspaceService, bool ownsPtyManager, VaultFileWatcherManager watcherManager) : IAsyncDisposable
{
    private readonly long startTimestamp = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
    private bool started;
    private bool disposed;

    private const long MaxDefaultRequestBodySize = 2 * 1024 * 1024;
    private const long MaxBufferedRequestBodySize = 16 * 1024 * 1024;

    public string BearerToken => bearerToken;
    public int Port { get; private set; }
    public Uri BaseUri => new($"http://127.0.0.1:{Port}");
    public RuntimeLockInfo? RuntimeInfo => lockManager.CurrentInfo;
    public DomainEventHub EventHub => eventHub;
    public ServerLifecycleState LifecycleState => lifecycleState;
    public IParleyWorkspaceService WorkspaceService => workspaceService;
    public IPtyManager PtyManager => ptyManager;

    public static ParleyServerApp Create(ParleyServerOptions options, IParleyWorkspaceService? workspaceService = null, IPtyManager? ptyManager = null, DomainEventHub? eventHub = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var resolvedAppData = ParleyPaths.ResolveAppDataRoot(options.AppDataRoot);
        var normalizedOptions = options with { AppDataRoot = resolvedAppData };

        RuntimeLockManager lockManager = new(resolvedAppData);
        lockManager.AcquireLock();

        try
        {
            var hub = eventHub ?? new DomainEventHub();
            var lifecycleState = new ServerLifecycleState(normalizedOptions.LifecycleMode);
            var ownsWorkspace = workspaceService is null;
            var workspace = workspaceService ?? new ParleyWorkspaceService(resolvedAppData, hub);

            var token = string.IsNullOrWhiteSpace(normalizedOptions.FixedToken) ? RuntimeLockManager.GenerateBearerToken() : normalizedOptions.FixedToken;

            ParleyServerApp? serverRef = null;
            var ownsPty = ptyManager is null;
            var pty = ptyManager
                ?? new PtyManager(
                    () => serverRef?.BaseUri.ToString() ?? "http://127.0.0.1",
                    token,
                    resolvedAppData);

            pty.SessionStateChanged += session =>
            {
                hub.Publish(session.VaultId, "pty.session_changed", payload: BuildPtySessionChangedPayload(session));

                if (!session.IsRunning)
                {
                    // The target PTY died: unstick threads still pending_agent on batches aimed at it.
                    _ = RevertPendingThreadsOnSessionExitAsync(workspace, session);
                }
            };

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole(options =>
            {
                // The daemon must never write to stdout: parley mcp auto-spawns it and
                // the child would share the parent's stdio pipes, so default console
                // logging would corrupt that stream on Unix. Everything goes to stderr.
                options.LogToStandardErrorThreshold = LogLevel.Trace;
            });

            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                kestrel.Listen(IPAddress.Loopback, normalizedOptions.Port);
                // Ordinary JSON routes cap out here; the two buffer-carrying routes
                // (/anchors/reconcile and the suggestion-decision route) raise the
                // per-request ceiling via IHttpMaxRequestBodySizeFeature (SEC-7).
                kestrel.Limits.MaxRequestBodySize = MaxDefaultRequestBodySize;
            });

            builder.Services.ConfigureHttpJsonOptions(json =>
            {
                json.SerializerOptions.TypeInfoResolverChain.Insert(0, ParleyServerJsonContext.Default);
                json.SerializerOptions.TypeInfoResolverChain.Insert(0, ParleyJsonContext.Default);
            });

            builder.Services.AddSingleton(normalizedOptions);
            builder.Services.AddSingleton(hub);
            builder.Services.AddSingleton(lifecycleState);
            builder.Services.AddSingleton<IDomainEventSink>(hub);
            builder.Services.AddSingleton(workspace);
            builder.Services.AddSingleton(pty);
            builder.Services.AddSingleton<IdleMonitorService>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<IdleMonitorService>());

            var app = builder.Build();
            var appLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(ParleyServerApp));

            app.UseWebSockets(new()
            {
                KeepAliveInterval = TimeSpan.FromSeconds(25)
            });

            long errorCounter = 0;

            app.Use(async (context, next) =>
            {
                try
                {
                    await next(context).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                {
                    // Client aborted request; do not write response.
                }
                catch (Exception ex)
                {
                    if (!context.Response.HasStarted)
                    {
                        var reference = Interlocked.Increment(ref errorCounter).ToString("x8");
                        var (statusCode, error) = MapException(ex, reference);

                        if (ex is not ParleyException)
                        {
                            // Untyped exceptions may carry absolute paths or internals: the
                            // client only sees a generic message plus the correlation
                            // reference, while the real exception stays in the log (SEC-7).
                            // Protocol-level rejections (413, malformed requests) are client
                            // faults — log them as warnings so they don't spam error level.
                            if (ex is BadHttpRequestException)
                            {
                                appLogger.LogWarning(ex, "Rejected malformed or oversized request for {Method} {Path} (ref {Reference}).", context.Request.Method, context.Request.Path, reference);
                            }
                            else
                            {
                                appLogger.LogError(ex, "Unhandled daemon error for {Method} {Path} (ref {Reference}).", context.Request.Method, context.Request.Path, reference);
                            }
                        }

                        context.Response.StatusCode = statusCode;
                        context.Response.ContentType = "application/json; charset=utf-8";
                        await JsonSerializer.SerializeAsync(
                            context.Response.Body,
                            error,
                            ParleyJsonContext.Compact.ErrorResponse,
                            context.RequestAborted).ConfigureAwait(false);
                    }
                    else
                    {
                        appLogger.LogWarning(ex, "Request failed after the response had started for {Method} {Path}.", context.Request.Method, context.Request.Path);
                    }
                }
            });

            app.UseMiddleware<LoopbackAuthMiddleware>(token);

            var idleMonitor = app.Services.GetRequiredService<IdleMonitorService>();
            app.Use(async (context, next) =>
            {
                idleMonitor.BeginRequest();
                try
                {
                    await next(context).ConfigureAwait(false);
                }
                finally
                {
                    idleMonitor.EndRequest();
                }
            });

            VaultFileWatcherManager watcherManager = new(workspace);

            ParleyServerApp serverApp = new(
                app,
                lockManager,
                hub,
                lifecycleState,
                workspace,
                pty,
                token,
                ownsWorkspace,
                ownsPty,
                watcherManager);

            serverRef = serverApp;

            serverApp.MapRoutes(app);

            app.Lifetime.ApplicationStopping.Register(() =>
            {
                lockManager.CleanupRuntimeInfo();
            });

            return serverApp;
        }
        catch
        {
            lockManager.Dispose();

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;

        try
        {
            if (started)
            {
                using CancellationTokenSource stopCts = new(TimeSpan.FromSeconds(5));
                await StopAsync(stopCts.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            watcherManager.Dispose();
            await eventHub.DisposeAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);

            if (ownsPtyManager)
            {
                await ptyManager.DisposeAsync().ConfigureAwait(false);
            }

            if (ownsWorkspaceService)
            {
                await workspaceService.DisposeAsync().ConfigureAwait(false);
            }

            lockManager.Dispose();
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        if (started)
        {
            return;
        }

        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        Port = ResolveBoundPort(app);

        RuntimeLockInfo info = new()
        {
            ProtocolVersion = 1,
            BinaryVersion = GetBinaryVersion(),
            Pid = Environment.ProcessId,
            Host = "127.0.0.1",
            Port = Port,
            Token = BearerToken,
            StartedAtUtc = startedAtUtc
        };

        lockManager.WriteRuntimeInfo(info);

        started = true;
    }

    public async Task RunUntilStoppedAsync(CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);

        TaskCompletionSource stoppedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var appStopReg =
            app.Lifetime.ApplicationStopping.Register(() => stoppedTcs.TrySetResult());
        using var callerReg =
            cancellationToken.Register(() => app.Lifetime.StopApplication());

        await stoppedTcs.Task.ConfigureAwait(false);
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!started)
        {
            return;
        }

        lockManager.CleanupRuntimeInfo();
        await app.StopAsync(cancellationToken).ConfigureAwait(false);
        await eventHub.DisposeAsync().ConfigureAwait(false);
        started = false;
    }

    private void MapRoutes(WebApplication app)
    {
        ILogger streamLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Parley.Server.Pty");
        var v1 = app.MapGroup("/v1");

        v1.MapGet("/health", () =>
        {
            var runningPtys = 0;
            var sessions = ptyManager.ListSessions();

            for (var i = 0; i < sessions.Count; i++)
            {
                if (sessions[i].IsRunning)
                {
                    runningPtys++;
                }
            }

            HealthResponse response = new()
            {
                ProtocolVersion = 1,
                BinaryVersion = GetBinaryVersion(),
                Pid = Environment.ProcessId,
                UptimeSec = (long)Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                ActivePtyCount = runningPtys
            };

            return Results.Json(response, ParleyJsonContext.Default.HealthResponse);
        });

        v1.MapGet("/vaults/{vaultId}/skills/status", async Task<IResult> (string vaultId, HttpContext ctx) =>
        {
            var vault = await workspaceService.GetVaultAsync(vaultId, ctx.RequestAborted).ConfigureAwait(false)
                ?? throw new ParleyNotFoundException($"Vault '{vaultId}' is not registered.", "vault_not_found");
            AgentSkillInstaller skillInstaller = new(GetBinaryVersion(), vault.CanonicalPath);
            return Results.Json(skillInstaller.GetStatus(), ParleyJsonContext.Default.SkillInstallStatusDto);
        });

        v1.MapPost("/vaults/{vaultId}/skills/install", async Task<IResult> (string vaultId, HttpContext ctx) =>
        {
            var vault = await workspaceService.GetVaultAsync(vaultId, ctx.RequestAborted).ConfigureAwait(false)
                ?? throw new ParleyNotFoundException($"Vault '{vaultId}' is not registered.", "vault_not_found");
            AgentSkillInstaller skillInstaller = new(GetBinaryVersion(), vault.CanonicalPath);
            return Results.Json(await skillInstaller.InstallOrUpdateAsync(ctx.RequestAborted).ConfigureAwait(false), ParleyJsonContext.Default.SkillInstallStatusDto);
        });

        v1.MapDelete("/vaults/{vaultId}/skills", async Task<IResult> (string vaultId, HttpContext ctx) =>
        {
            var vault = await workspaceService.GetVaultAsync(vaultId, ctx.RequestAborted).ConfigureAwait(false)
                ?? throw new ParleyNotFoundException($"Vault '{vaultId}' is not registered.", "vault_not_found");
            AgentSkillInstaller skillInstaller = new(GetBinaryVersion(), vault.CanonicalPath);
            return Results.Json(await skillInstaller.RemoveAllAsync(ctx.RequestAborted).ConfigureAwait(false), ParleyJsonContext.Default.SkillInstallStatusDto);
        });

        v1.MapPost("/vaults/register", async Task<IResult> (HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.RegisterVaultRequest).ConfigureAwait(false);

            var entry = await workspaceService.RegisterVaultAsync(request, ctx.RequestAborted).ConfigureAwait(false);
            watcherManager.EnsureWatching(entry.VaultId, entry.CanonicalPath);

            if (app.Services.GetRequiredService<ParleyServerOptions>().AutoInstallSkills)
            {
                try
                {
                    AgentSkillInstaller skillInstaller = new(GetBinaryVersion(), entry.CanonicalPath);
                    await skillInstaller.InstallOrUpdateAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await Console.Error.WriteLineAsync($"skills: auto-install for vault '{entry.VaultId}' failed ({ex.Message})").ConfigureAwait(false);
                }
            }

            // Daemon-restart sweep: PTY sessions are children of this daemon, so any
            // batch targeting a session that is not running here belongs to a previous
            // daemon lifetime whose exit hook can never fire. Unstick those threads.
            // Best-effort: a failed sweep must never fail the registration.
            try
            {
                HashSet<string> liveSessionIds = new(StringComparer.Ordinal);

                foreach (var session in ptyManager.ListSessions())
                {
                    if (session.IsRunning)
                    {
                        liveSessionIds.Add(session.SessionId);
                    }
                }

                await workspaceService.RevertOrphanedPendingThreadsAsync(entry.VaultId, liveSessionIds, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync($"pty: orphaned pending-thread sweep for vault '{entry.VaultId}' failed ({ex.Message})").ConfigureAwait(false);
            }

            return Results.Json(entry, ParleyJsonContext.Default.VaultRegistrationEntry);
        });

        v1.MapGet("/vaults/{vaultId}/threads", async (
            string vaultId,
            HttpContext ctx) =>
        {
            var file = ctx.Request.Query["file"].FirstOrDefault();
            var statusRaw = ctx.Request.Query["status"].FirstOrDefault();
            var pendingRaw = ctx.Request.Query["pending"].FirstOrDefault();

            var pendingOnly = ParseBoolQuery(pendingRaw);
            ThreadStatus? statusFilter = null;

            if (!string.IsNullOrWhiteSpace(statusRaw))
            {
                if (string.Equals(statusRaw, "open", StringComparison.OrdinalIgnoreCase))
                {
                    statusFilter = ThreadStatus.Open;
                }
                else if (string.Equals(statusRaw, "resolved", StringComparison.OrdinalIgnoreCase))
                {
                    statusFilter = ThreadStatus.Resolved;
                }
                else if (string.Equals(statusRaw, "pending_agent", StringComparison.OrdinalIgnoreCase))
                {
                    pendingOnly = true;
                }
                else if (string.Equals(statusRaw, "all", StringComparison.OrdinalIgnoreCase))
                {
                    statusFilter = null;
                }
                else
                {
                    throw new ParleyValidationException($"Invalid status filter '{statusRaw}'. Expected open, resolved, pending_agent, or all.");
                }
            }

            var threads = await workspaceService.ListThreadsAsync(vaultId, file, statusFilter, pendingOnly, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(threads, ParleyJsonContext.Default.IReadOnlyListThreadSummaryDto);
        });

        v1.MapGet("/vaults/{vaultId}/threads/{threadId}", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            int? contextLines = null;
            var contextRaw = ctx.Request.Query["context_lines"].FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(contextRaw))
            {
                if (!int.TryParse(contextRaw, out var parsedLines) || parsedLines < 0 || parsedLines > 200)
                {
                    throw new ParleyValidationException("Query parameter 'context_lines' must be an integer between 0 and 200.");
                }

                contextLines = parsedLines;
            }

            var summary = await workspaceService.GetThreadByIdAsync(vaultId, threadId, contextLines, ctx.RequestAborted).ConfigureAwait(false);

            if (summary is null)
            {
                throw new ParleyNotFoundException($"Thread '{threadId}' was not found in vault '{vaultId}'.", "thread_not_found");
            }

            return Results.Json(summary, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapGet("/vaults/{vaultId}/files/{**relpath}", async (
            string vaultId,
            string relpath,
            HttpContext ctx) =>
        {
            var doc = await workspaceService.GetFileThreadsAsync(vaultId, relpath, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(doc, ParleyJsonContext.Default.FileThreadsDocument);
        });

        v1.MapPost("/vaults/{vaultId}/threads", async (
            string vaultId,
            HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.CreateThreadRequest).ConfigureAwait(false);

            var created = await workspaceService.CreateThreadAsync(vaultId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(created, ParleyJsonContext.Default.ThreadSummaryDto, statusCode: StatusCodes.Status201Created);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/comments", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.AddCommentRequest).ConfigureAwait(false);

            var updated = await workspaceService.AddCommentAsync(vaultId, threadId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPut("/vaults/{vaultId}/threads/{threadId}/comments/{commentId}", async (
            string vaultId,
            string threadId,
            string commentId,
            HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.UpdateCommentRequest).ConfigureAwait(false);

            var updated = await workspaceService.UpdateCommentAsync(vaultId, threadId, commentId, request.Body, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapDelete("/vaults/{vaultId}/threads/{threadId}/comments/{commentId}", async (
            string vaultId,
            string threadId,
            string commentId,
            HttpContext ctx) =>
        {
            await workspaceService.DeleteCommentAsync(vaultId, threadId, commentId, ctx.RequestAborted).ConfigureAwait(false);

            return Results.NoContent();
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/suggestions", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.AddSuggestionRequest).ConfigureAwait(false);

            var updated = await workspaceService.AddSuggestionAsync(vaultId, threadId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/suggestions/{suggestionId}/decision", async (
            string vaultId,
            string threadId,
            string suggestionId,
            HttpContext ctx) =>
        {
            RaiseMaxRequestBodySize(ctx);
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.SuggestionDecisionRequest).ConfigureAwait(false);

            var updated = await workspaceService.DecideSuggestionAsync(vaultId, threadId, suggestionId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/resolve", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.ResolveThreadRequest).ConfigureAwait(false);

            var updated = await workspaceService.ResolveThreadAsync(vaultId, threadId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/reanchor", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.ReanchorThreadRequest).ConfigureAwait(false);

            var updated = await workspaceService.ReanchorThreadAsync(vaultId, threadId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapDelete("/vaults/{vaultId}/threads/{threadId}", async (string vaultId, string threadId, HttpContext ctx) =>
        {
            var deleted = await workspaceService.DeleteThreadAsync(vaultId, threadId, ctx.RequestAborted).ConfigureAwait(false);

            if (!deleted)
            {
                throw new ParleyNotFoundException($"Thread '{threadId}' not found.", "thread_not_found");
            }

            return Results.Json(new() { Ok = true }, ParleyServerJsonContext.Default.OkStatusResponse);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/read", async (string vaultId, string threadId, HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(ctx, ParleyJsonContext.Default.SetThreadUnreadRequest).ConfigureAwait(false);

            var updated = await workspaceService.SetThreadUnreadAsync(vaultId, threadId, request.Unread, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/tags", async (string vaultId, string threadId, HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(ctx, ParleyJsonContext.Default.SetThreadTagsRequest).ConfigureAwait(false);

            var updated = await workspaceService.SetThreadTagsAsync(vaultId, threadId, request.Tags, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/unsend", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            var updated = await workspaceService.UnsendThreadAsync(vaultId, threadId, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/anchors/reconcile", async (
            string vaultId,
            HttpContext ctx) =>
        {
            RaiseMaxRequestBodySize(ctx);
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.ReconcileBufferRequest).ConfigureAwait(false);

            var doc = await workspaceService.ReconcileBufferAsync(vaultId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(doc, ParleyJsonContext.Default.FileThreadsDocument);
        });

        v1.MapPost("/vaults/{vaultId}/files/rename", async (
            string vaultId,
            HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.RenameFileRequest).ConfigureAwait(false);

            await workspaceService.RenamePathAsync(vaultId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(new() { Ok = true }, ParleyServerJsonContext.Default.OkStatusResponse);
        });

        v1.MapPost("/vaults/{vaultId}/batches", async (
            string vaultId,
            HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.CreateBatchRequest).ConfigureAwait(false);

            IPtySession? targetSession = null;

            if (!string.IsNullOrWhiteSpace(request.TargetPtySessionId))
            {
                targetSession = ptyManager.GetSession(request.TargetPtySessionId);
                if (targetSession is not { IsRunning: true })
                {
                    throw new ParleyConflictException(
                        $"Target PTY session '{request.TargetPtySessionId}' is not running.",
                        "pty_session_not_running");
                }
            }

            var manifest = await workspaceService.CreateBatchAsync(vaultId, request, ctx.RequestAborted).ConfigureAwait(false);

            if (targetSession is not null)
            {
                await targetSession.InjectPromptAsync(manifest.HandoffPrompt, request.AutoSubmit, ctx.RequestAborted).ConfigureAwait(false);
            }

            return Results.Json(manifest, ParleyJsonContext.Default.ReviewBatchManifest, statusCode: StatusCodes.Status201Created);
        });

        v1.MapGet("/vaults/{vaultId}/batches/{batchId}", async (
            string vaultId,
            string batchId,
            HttpContext ctx) =>
        {
            var contextLines = 8;
            var contextRaw = ctx.Request.Query["context_lines"].FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(contextRaw))
            {
                if (!int.TryParse(contextRaw, out contextLines) || contextLines < 0 || contextLines > 200)
                {
                    throw new ParleyValidationException("Query parameter 'context_lines' must be an integer between 0 and 200.");
                }
            }

            var manifest = await workspaceService.GetBatchAsync(vaultId, batchId, contextLines, ctx.RequestAborted).ConfigureAwait(false);

            if (manifest is null)
            {
                throw new ParleyNotFoundException($"Batch '{batchId}' was not found in vault '{vaultId}'.");
            }

            return Results.Json(manifest, ParleyJsonContext.Default.ReviewBatchManifest);
        });

        v1.MapGet("/pty/sessions", IResult (HttpContext ctx) =>
        {
            var vaultId = ctx.Request.Query["vault_id"].FirstOrDefault();
            var sessions = ptyManager.ListSessions(
                string.IsNullOrWhiteSpace(vaultId) ? null : vaultId);

            var dtos = new PtySessionInfoDto[sessions.Count];

            for (var i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                dtos[i] = new()
                {
                    SessionId = s.SessionId,
                    VaultId = s.VaultId,
                    Label = s.Label,
                    WorkingDirectory = s.WorkingDirectory,
                    Columns = s.Columns,
                    Rows = s.Rows,
                    IsRunning = s.IsRunning,
                    ExitCode = s.ExitCode,
                    CreatedAtUtc = s.CreatedAtUtc,
                    LastOutputUtc = s.LastOutputUtc
                };
            }

            return Results.Json(
                (IReadOnlyList<PtySessionInfoDto>)dtos,
                ParleyServerJsonContext.Default.IReadOnlyListPtySessionInfoDto);
        });

        v1.MapPost("/pty/sessions", async Task<IResult> (HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyServerJsonContext.Default.CreatePtySessionRequest).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(request.VaultId))
            {
                throw new ParleyValidationException("Field 'vault_id' is required.");
            }

            ParleyPaths.ValidateIdentifier(request.VaultId, "vault_id");

            var vault = await workspaceService.GetVaultAsync(request.VaultId, ctx.RequestAborted).ConfigureAwait(false);

            if (vault is null)
            {
                throw new ParleyNotFoundException($"Vault '{request.VaultId}' is not registered.", "vault_not_found");
            }

            var vaultRoot = Path.GetFullPath(vault.CanonicalPath);
            var workingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? vaultRoot
                : Path.GetFullPath(Path.Combine(vaultRoot, request.WorkingDirectory));
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.TrimEndingDirectorySeparator(workingDirectory), Path.TrimEndingDirectorySeparator(vaultRoot), pathComparison))
            {
                workingDirectory = ParleyPaths.EnsureInsideRoot(vaultRoot, workingDirectory);
            }

            var session = await ptyManager.CreateSessionAsync(
                request.VaultId,
                vault.CanonicalPath,
                workingDirectory,
                request.Command,
                request.Label,
                request.Columns,
                request.Rows,
                null,
                ctx.RequestAborted).ConfigureAwait(false);

            PtySessionInfoDto created = new()
            {
                SessionId = session.SessionId,
                VaultId = session.VaultId,
                Label = session.Label,
                WorkingDirectory = session.WorkingDirectory,
                Columns = session.Columns,
                Rows = session.Rows,
                IsRunning = session.IsRunning,
                ExitCode = session.ExitCode,
                CreatedAtUtc = session.CreatedAtUtc,
                LastOutputUtc = session.LastOutputUtc
            };

            return Results.Json(created, ParleyServerJsonContext.Default.PtySessionInfoDto, statusCode: StatusCodes.Status201Created);
        });

        v1.MapDelete("/pty/sessions/{sessionId}", async Task<IResult> (string sessionId, HttpContext ctx) =>
        {
            var terminated = await ptyManager.TerminateSessionAsync(sessionId, ctx.RequestAborted).ConfigureAwait(false);

            if (!terminated)
            {
                throw new ParleyNotFoundException($"PTY session '{sessionId}' was not found.", "pty_session_not_found");
            }

            return Results.Json(new() { Ok = true }, ParleyServerJsonContext.Default.OkStatusResponse);
        });

        v1.MapPost("/pty/sessions/{sessionId}/inject", async Task<IResult> (string sessionId, HttpContext ctx) =>
        {
            var request = await ReadJsonBodyAsync(
                ctx,
                ParleyServerJsonContext.Default.InjectPtyPromptRequest).ConfigureAwait(false);

            var session = ptyManager.GetSession(sessionId);

            if (session is null)
            {
                throw new ParleyNotFoundException($"PTY session '{sessionId}' was not found.", "pty_session_not_found");
            }

            if (!session.IsRunning)
            {
                throw new ParleyConflictException($"PTY session '{sessionId}' is not running.");
            }

            await session.InjectPromptAsync(request.PromptText, request.AutoSubmit, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(new() { Ok = true }, ParleyServerJsonContext.Default.OkStatusResponse);
        });

        v1.Map("/pty/{sessionId}/stream", async (string sessionId, HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                throw new ParleyValidationException("Endpoint '/v1/pty/{sessionId}/stream' requires a WebSocket upgrade request.");
            }

            var session = ptyManager.GetSession(sessionId);

            if (session is null)
            {
                throw new ParleyNotFoundException($"PTY session '{sessionId}' was not found.", "pty_session_not_found");
            }

            var replay = ParseBoolQuery(ctx.Request.Query["replay"].FirstOrDefault());

            var subProtocol = ctx.Items.TryGetValue(LoopbackAuthMiddleware.SelectedWsProtocolItemKey, out var selectedObj) ? selectedObj as string : null;

            using var ws = subProtocol is not null ? await ctx.WebSockets.AcceptWebSocketAsync(subProtocol).ConfigureAwait(false) : await ctx.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                ctx.RequestAborted,
                app.Lifetime.ApplicationStopping);

            await PtyWebSocketHandler.HandleAsync(ws, session, replay, linkedCts.Token, streamLogger).ConfigureAwait(false);
        });

        v1.Map("/events", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                throw new ParleyValidationException("Endpoint '/v1/events' requires a WebSocket upgrade request.");
            }

            var vaultId = ctx.Request.Query["vault_id"].FirstOrDefault();

            if (string.IsNullOrWhiteSpace(vaultId))
            {
                throw new ParleyValidationException("Query parameter 'vault_id' is required.");
            }

            ParleyPaths.ValidateIdentifier(vaultId, "vault_id");
            var registeredVault = await workspaceService.GetVaultAsync(vaultId, ctx.RequestAborted).ConfigureAwait(false);

            if (registeredVault is null)
            {
                throw new ParleyNotFoundException($"Vault '{vaultId}' is not registered.", "vault_not_found");
            }

            long? sinceSeq = null;
            var sinceRaw = ctx.Request.Query["since_seq"].FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(sinceRaw))
            {
                if (!long.TryParse(sinceRaw, out var parsedSeq) || parsedSeq < 0)
                {
                    throw new ParleyValidationException("Query parameter 'since_seq' must be a non-negative integer.");
                }

                sinceSeq = parsedSeq;
            }

            // UI tagging + lifecycle mode updates: the Obsidian plugin connects with
            // client=ui&lifecycle=<mode>; MCP monitor connections carry neither.
            var isUiClient = string.Equals(ctx.Request.Query["client"].FirstOrDefault(), "ui", StringComparison.Ordinal);

            var lifecycleRaw = ctx.Request.Query["lifecycle"].FirstOrDefault();
            var hasLifecycleParam = !string.IsNullOrWhiteSpace(lifecycleRaw);
            Lifecycle lifecycleMode = Lifecycle.Persistent;

            if (hasLifecycleParam && !LifecycleParsing.TryParse(lifecycleRaw, out lifecycleMode))
            {
                throw new ParleyValidationException($"Query parameter 'lifecycle' must be one of: {LifecycleParsing.ValidValues}.");
            }

            var subProtocol = ctx.Items.TryGetValue(LoopbackAuthMiddleware.SelectedWsProtocolItemKey, out var selectedObj) ? selectedObj as string : null;

            using var ws = subProtocol is not null ? await ctx.WebSockets.AcceptWebSocketAsync(subProtocol).ConfigureAwait(false) : await ctx.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);

            // Last UI connection wins. Applied only after the UI count becomes visible
            // (inside HandleWebSocketAsync) so the idle loop never evaluates a new mode
            // against a stale uiAbsentSince from the previous absence.
            Action? onUiClientRegistered = null;
            if (isUiClient && hasLifecycleParam)
            {
                var uiLifecycleMode = lifecycleMode;
                onUiClientRegistered = () => lifecycleState.SetMode(uiLifecycleMode);
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                ctx.RequestAborted,
                app.Lifetime.ApplicationStopping);

            await eventHub.HandleWebSocketAsync(ws, vaultId, sinceSeq, isUiClient, linkedCts.Token, onUiClientRegistered).ConfigureAwait(false);
        });
    }

    private static async Task<T> ReadJsonBodyAsync<T>(HttpContext context, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            var payload = await JsonSerializer.DeserializeAsync(context.Request.Body, typeInfo, context.RequestAborted).ConfigureAwait(false);

            if (payload is null)
            {
                throw new ParleyValidationException("Request JSON body cannot be null.");
            }

            return payload;
        }
        catch (JsonException ex)
        {
            throw new ParleyValidationException($"Malformed JSON request body: {ex.Message}");
        }
    }

    /// <summary>
    /// Raises the per-request body ceiling for the two routes that carry full document
    /// buffers (SEC-7): /anchors/reconcile and the suggestion-decision route send
    /// document_text, which legitimately exceeds the default server limit.
    /// </summary>
    private static void RaiseMaxRequestBodySize(HttpContext context)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } feature)
        {
            feature.MaxRequestBodySize = MaxBufferedRequestBodySize;
        }
    }

    private static bool ParseBoolQuery(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "1", StringComparison.Ordinal);
    }

    private static async Task RevertPendingThreadsOnSessionExitAsync(IParleyWorkspaceService workspaceService, IPtySession session)
    {
        try
        {
            await workspaceService.RevertPendingThreadsForSessionAsync(session.VaultId, session.SessionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Cleanup is best-effort: a failure must never take down the daemon, and the
            // unsend endpoint remains available for manual recovery.
            await Console.Error.WriteLineAsync($"pty: pending-thread revert for exited session '{session.SessionId}' failed ({ex.Message})").ConfigureAwait(false);
        }
    }

    private static byte[] BuildPtySessionChangedPayload(IPtySession session)
    {
        var stream = new MemoryStream();
        var writer = new Utf8JsonWriter(stream);

        writer.WriteStartObject();
        writer.WritePropertyName("session_id");
        writer.WriteStringValue(session.SessionId);
        writer.WritePropertyName("state");
        writer.WriteStringValue(session.IsRunning ? "started" : "exited");

        if (!session.IsRunning)
        {
            writer.WritePropertyName("exit_code");

            if (session.ExitCode.HasValue)
            {
                writer.WriteNumberValue(session.ExitCode.Value);
            }
            else
            {
                writer.WriteNullValue();
            }
        }

        writer.WriteEndObject();
        writer.Flush();

        return stream.ToArray();
    }

    private static (int StatusCode, ErrorResponse Error) MapException(Exception ex, string reference)
    {
        return ex switch
        {
            ParleyValidationException pve => (StatusCodes.Status400BadRequest, new() { Error = pve.Message, Code = pve.Code }),
            ParleyNotFoundException pnfe => (StatusCodes.Status404NotFound, new() { Error = pnfe.Message, Code = pnfe.Code }),
            ParleyConflictException pce => (StatusCodes.Status409Conflict, new() { Error = pce.Message, Code = pce.Code }),
            ParleyException pe => (StatusCodes.Status400BadRequest, new() { Error = pe.Message, Code = pe.Code }),
            // Typed Parley* exceptions carry user-safe messages; every other exception may
            // leak absolute paths or internals, so the client gets a generic message plus a
            // stable correlation reference while the real exception goes to the log (SEC-7).
            ArgumentException => (StatusCodes.Status400BadRequest, new() { Error = $"validation error (ref {reference})", Code = "validation_error" }),
            FormatException => (StatusCodes.Status400BadRequest, new() { Error = $"validation error (ref {reference})", Code = "validation_error" }),
            KeyNotFoundException => (StatusCodes.Status404NotFound, new() { Error = $"not found (ref {reference})", Code = "not_found" }),
            FileNotFoundException => (StatusCodes.Status404NotFound, new() { Error = $"not found (ref {reference})", Code = "not_found" }),
            DirectoryNotFoundException => (StatusCodes.Status404NotFound, new() { Error = $"not found (ref {reference})", Code = "not_found" }),
            InvalidOperationException => (StatusCodes.Status409Conflict, new() { Error = $"conflict (ref {reference})", Code = "conflict" }),
            // Kestrel raises BadHttpRequestException for protocol-level rejections
            // (e.g. 413 when a body exceeds the request-size limit); preserve the
            // status the server chose instead of flattening it into a 500.
            BadHttpRequestException bhre => bhre.StatusCode switch
            {
                StatusCodes.Status413RequestEntityTooLarge => (StatusCodes.Status413RequestEntityTooLarge, new() { Error = "request body too large", Code = "body_too_large" }),
                _ => (bhre.StatusCode, new() { Error = $"bad request (ref {reference})", Code = "bad_request" })
            },
            _ => (StatusCodes.Status500InternalServerError, new() { Error = $"internal error (ref {reference})", Code = "internal_error" })
        };
    }

    private static int ResolveBoundPort(WebApplication app)
    {
        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>();

        if (addresses is not null)
        {
            foreach (var address in addresses.Addresses)
            {
                if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Port > 0)
                {
                    return uri.Port;
                }
            }
        }

        throw new InvalidOperationException("Failed to determine bound Kestrel port.");
    }

    public static string GetBinaryVersion()
    {
        var asm = typeof(ParleyServerApp).Assembly;
        var infoVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            var plusIdx = infoVersion.IndexOf('+');

            return plusIdx > 0 ? infoVersion[..plusIdx] : infoVersion;
        }

        return asm.GetName().Version?.ToString(3) ?? "0.1.0";
    }
}

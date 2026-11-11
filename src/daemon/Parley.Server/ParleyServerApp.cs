using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

public sealed class ParleyServerApp(
    WebApplication app,
    RuntimeLockManager lockManager,
    DomainEventHub eventHub,
    IParleyWorkspaceService workspaceService,
    IPtyManager ptyManager,
    string bearerToken,
    bool ownsWorkspaceService,
    bool ownsPtyManager,
    VaultFileWatcherManager watcherManager) : IAsyncDisposable
{
    private readonly long startTimestamp = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
    private bool started;
    private bool disposed;

    public string BearerToken => bearerToken;
    public int Port { get; private set; }
    public Uri BaseUri => new($"http://127.0.0.1:{Port}");
    public RuntimeLockInfo? RuntimeInfo => lockManager.CurrentInfo;
    public DomainEventHub EventHub => eventHub;
    public IParleyWorkspaceService WorkspaceService => workspaceService;
    public IPtyManager PtyManager => ptyManager;

    public static ParleyServerApp Create(
        ParleyServerOptions options,
        IParleyWorkspaceService? workspaceService = null,
        IPtyManager? ptyManager = null,
        DomainEventHub? eventHub = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        string resolvedAppData = ParleyPaths.ResolveAppDataRoot(options.AppDataRoot);
        ParleyServerOptions normalizedOptions = options with { AppDataRoot = resolvedAppData };

        RuntimeLockManager lockManager = new(resolvedAppData);
        lockManager.AcquireLock();

        try
        {
            DomainEventHub hub = eventHub ?? new DomainEventHub();
            bool ownsWorkspace = workspaceService is null;
            IParleyWorkspaceService workspace = workspaceService ?? new ParleyWorkspaceService(resolvedAppData, hub);

            string token = string.IsNullOrWhiteSpace(normalizedOptions.FixedToken) ? RuntimeLockManager.GenerateBearerToken() : normalizedOptions.FixedToken;

            ParleyServerApp? serverRef = null;
            bool ownsPty = ptyManager is null;
            IPtyManager pty = ptyManager ?? new PtyManager(() => serverRef?.BaseUri.ToString() ?? "http://127.0.0.1", token);

            pty.SessionStateChanged += session =>
            {
                hub.Publish(session.VaultId, "pty.session_changed", payload: BuildPtySessionChangedPayload(session));
            };

            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();

            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                kestrel.Listen(IPAddress.Loopback, normalizedOptions.Port);
            });

            builder.Services.ConfigureHttpJsonOptions(json =>
            {
                json.SerializerOptions.TypeInfoResolverChain.Insert(0, ParleyServerJsonContext.Default);
                json.SerializerOptions.TypeInfoResolverChain.Insert(0, ParleyJsonContext.Default);
            });

            builder.Services.AddSingleton(normalizedOptions);
            builder.Services.AddSingleton(hub);
            builder.Services.AddSingleton<IDomainEventSink>(hub);
            builder.Services.AddSingleton(workspace);
            builder.Services.AddSingleton(pty);
            builder.Services.AddSingleton<IdleMonitorService>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<IdleMonitorService>());

            WebApplication app = builder.Build();

            app.UseWebSockets(new WebSocketOptions
            {
                KeepAliveInterval = TimeSpan.FromSeconds(25)
            });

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
                        (int statusCode, ErrorResponse error) = MapException(ex);
                        context.Response.StatusCode = statusCode;
                        context.Response.ContentType = "application/json; charset=utf-8";
                        await JsonSerializer.SerializeAsync(
                            context.Response.Body,
                            error,
                            ParleyJsonContext.Compact.ErrorResponse,
                            context.RequestAborted).ConfigureAwait(false);
                    }
                }
            });

            app.UseMiddleware<LoopbackAuthMiddleware>(token);

            IdleMonitorService idleMonitor = app.Services.GetRequiredService<IdleMonitorService>();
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

        if (app.Services.GetRequiredService<ParleyServerOptions>().AutoInstallSkills)
        {
            try
            {
                AgentSkillInstaller skillInstaller = new(GetBinaryVersion());
                await skillInstaller.InstallOrUpdateAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Skill installation failure must not block daemon startup.
                // Broad on purpose: a malformed PARLEY_SKILLS_HOME throws ArgumentException
                // from Path.GetFullPath inside the installer constructor.
            }
        }

        started = true;
    }

    public async Task RunUntilStoppedAsync(CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken).ConfigureAwait(false);

        TaskCompletionSource stoppedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration appStopReg =
            app.Lifetime.ApplicationStopping.Register(() => stoppedTcs.TrySetResult());
        using CancellationTokenRegistration callerReg =
            cancellationToken.Register(() => app.Lifetime.StopApplication());

        await stoppedTcs.Task.ConfigureAwait(false);
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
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

    private void MapRoutes(WebApplication app)
    {
        RouteGroupBuilder v1 = app.MapGroup("/v1");

        v1.MapGet("/health", () =>
        {
            int runningPtys = 0;
            IReadOnlyList<IPtySession> sessions = ptyManager.ListSessions();

            for (int i = 0; i < sessions.Count; i++)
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

        AgentSkillInstaller skillInstaller = new(GetBinaryVersion());

        v1.MapGet("/skills/status", () =>
            Results.Json(skillInstaller.GetStatus(), ParleyJsonContext.Default.SkillInstallStatusDto));

        v1.MapPost("/skills/install", async (HttpContext ctx) =>
            Results.Json(await skillInstaller.InstallOrUpdateAsync(ctx.RequestAborted).ConfigureAwait(false), ParleyJsonContext.Default.SkillInstallStatusDto));

        v1.MapDelete("/skills", async (HttpContext ctx) =>
            Results.Json(await skillInstaller.RemoveAllAsync(ctx.RequestAborted).ConfigureAwait(false), ParleyJsonContext.Default.SkillInstallStatusDto));

        v1.MapPost("/vaults/register", async Task<IResult> (HttpContext ctx) =>
        {
            RegisterVaultRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.RegisterVaultRequest).ConfigureAwait(false);

            VaultRegistrationEntry entry = await workspaceService.RegisterVaultAsync(request, ctx.RequestAborted).ConfigureAwait(false);
            watcherManager.EnsureWatching(entry.VaultId, entry.CanonicalPath);

            return Results.Json(entry, ParleyJsonContext.Default.VaultRegistrationEntry);
        });

        v1.MapGet("/vaults/{vaultId}/threads", async (
            string vaultId,
            HttpContext ctx) =>
        {
            string? file = ctx.Request.Query["file"].FirstOrDefault();
            string? statusRaw = ctx.Request.Query["status"].FirstOrDefault();
            string? pendingRaw = ctx.Request.Query["pending"].FirstOrDefault();

            bool pendingOnly = ParseBoolQuery(pendingRaw);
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

            IReadOnlyList<ThreadSummaryDto> threads = await workspaceService.ListThreadsAsync(vaultId, file, statusFilter, pendingOnly, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(threads, ParleyJsonContext.Default.IReadOnlyListThreadSummaryDto);
        });

        v1.MapGet("/vaults/{vaultId}/threads/{threadId}", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            int? contextLines = null;
            string? contextRaw = ctx.Request.Query["context_lines"].FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(contextRaw))
            {
                if (!int.TryParse(contextRaw, out int parsedLines) || parsedLines < 0 || parsedLines > 200)
                {
                    throw new ParleyValidationException("Query parameter 'context_lines' must be an integer between 0 and 200.");
                }

                contextLines = parsedLines;
            }

            ThreadSummaryDto? summary = await workspaceService.GetThreadByIdAsync(vaultId, threadId, contextLines, ctx.RequestAborted).ConfigureAwait(false);

            if (summary is null)
            {
                throw new ParleyNotFoundException($"Thread '{threadId}' was not found in vault '{vaultId}'.");
            }

            return Results.Json(summary, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapGet("/vaults/{vaultId}/files/{**relpath}", async (
            string vaultId,
            string relpath,
            HttpContext ctx) =>
        {
            FileThreadsDocument doc = await workspaceService.GetFileThreadsAsync(vaultId, relpath, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(doc, ParleyJsonContext.Default.FileThreadsDocument);
        });

        v1.MapPost("/vaults/{vaultId}/threads", async (
            string vaultId,
            HttpContext ctx) =>
        {
            CreateThreadRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.CreateThreadRequest).ConfigureAwait(false);

            ThreadSummaryDto created = await workspaceService.CreateThreadAsync(vaultId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(created, ParleyJsonContext.Default.ThreadSummaryDto, statusCode: StatusCodes.Status201Created);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/comments", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            AddCommentRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.AddCommentRequest).ConfigureAwait(false);

            ThreadSummaryDto updated = await workspaceService.AddCommentAsync(vaultId, threadId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/suggestions", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            AddSuggestionRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.AddSuggestionRequest).ConfigureAwait(false);

            ThreadSummaryDto updated = await workspaceService.AddSuggestionAsync(vaultId, threadId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/suggestions/{suggestionId}/decision", async (
            string vaultId,
            string threadId,
            string suggestionId,
            HttpContext ctx) =>
        {
            SuggestionDecisionRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.SuggestionDecisionRequest).ConfigureAwait(false);

            ThreadSummaryDto updated = await workspaceService.DecideSuggestionAsync(vaultId, threadId, suggestionId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/resolve", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            ResolveThreadRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.ResolveThreadRequest).ConfigureAwait(false);

            ThreadSummaryDto updated = await workspaceService.ResolveThreadAsync(vaultId, threadId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/reanchor", async (
            string vaultId,
            string threadId,
            HttpContext ctx) =>
        {
            ReanchorThreadRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.ReanchorThreadRequest).ConfigureAwait(false);

            ThreadSummaryDto updated = await workspaceService.ReanchorThreadAsync(vaultId, threadId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapDelete("/vaults/{vaultId}/threads/{threadId}", async (string vaultId, string threadId, HttpContext ctx) =>
        {
            bool deleted = await workspaceService.DeleteThreadAsync(vaultId, threadId, ctx.RequestAborted).ConfigureAwait(false);

            if (!deleted)
            {
                throw new ParleyNotFoundException($"Thread '{threadId}' not found.", "thread_not_found");
            }

            return Results.Json(new OkStatusResponse { Ok = true }, ParleyServerJsonContext.Default.OkStatusResponse);
        });

        v1.MapPost("/vaults/{vaultId}/threads/{threadId}/read", async (string vaultId, string threadId, HttpContext ctx) =>
        {
            SetThreadUnreadRequest request = await ReadJsonBodyAsync(ctx, ParleyJsonContext.Default.SetThreadUnreadRequest).ConfigureAwait(false);

            ThreadSummaryDto updated = await workspaceService.SetThreadUnreadAsync(vaultId, threadId, request.Unread, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(updated, ParleyJsonContext.Default.ThreadSummaryDto);
        });

        v1.MapPost("/vaults/{vaultId}/anchors/reconcile", async (
            string vaultId,
            HttpContext ctx) =>
        {
            ReconcileBufferRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.ReconcileBufferRequest).ConfigureAwait(false);

            FileThreadsDocument doc = await workspaceService.ReconcileBufferAsync(vaultId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(doc, ParleyJsonContext.Default.FileThreadsDocument);
        });

        v1.MapPost("/vaults/{vaultId}/files/rename", async (
            string vaultId,
            HttpContext ctx) =>
        {
            RenameFileRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyJsonContext.Default.RenameFileRequest).ConfigureAwait(false);

            await workspaceService.RenamePathAsync(vaultId, request, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(new OkStatusResponse { Ok = true }, ParleyServerJsonContext.Default.OkStatusResponse);
        });

        v1.MapPost("/vaults/{vaultId}/batches", async (
            string vaultId,
            HttpContext ctx) =>
        {
            CreateBatchRequest request = await ReadJsonBodyAsync(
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

            ReviewBatchManifest manifest = await workspaceService.CreateBatchAsync(vaultId, request, ctx.RequestAborted).ConfigureAwait(false);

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
            int contextLines = 8;
            string? contextRaw = ctx.Request.Query["context_lines"].FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(contextRaw))
            {
                if (!int.TryParse(contextRaw, out contextLines) || contextLines < 0 || contextLines > 200)
                {
                    throw new ParleyValidationException("Query parameter 'context_lines' must be an integer between 0 and 200.");
                }
            }

            ReviewBatchManifest? manifest = await workspaceService.GetBatchAsync(vaultId, batchId, contextLines, ctx.RequestAborted).ConfigureAwait(false);

            if (manifest is null)
            {
                throw new ParleyNotFoundException($"Batch '{batchId}' was not found in vault '{vaultId}'.");
            }

            return Results.Json(manifest, ParleyJsonContext.Default.ReviewBatchManifest);
        });

        v1.MapGet("/pty/sessions", IResult (HttpContext ctx) =>
        {
            string? vaultId = ctx.Request.Query["vault_id"].FirstOrDefault();
            IReadOnlyList<IPtySession> sessions = ptyManager.ListSessions(
                string.IsNullOrWhiteSpace(vaultId) ? null : vaultId);

            PtySessionInfoDto[] dtos = new PtySessionInfoDto[sessions.Count];

            for (int i = 0; i < sessions.Count; i++)
            {
                IPtySession s = sessions[i];
                dtos[i] = new PtySessionInfoDto
                {
                    SessionId = s.SessionId,
                    VaultId = s.VaultId,
                    Label = s.Label,
                    WorkingDirectory = s.WorkingDirectory,
                    Columns = s.Columns,
                    Rows = s.Rows,
                    IsRunning = s.IsRunning,
                    ExitCode = s.ExitCode,
                    CreatedAtUtc = s.CreatedAtUtc
                };
            }

            return Results.Json(
                (IReadOnlyList<PtySessionInfoDto>)dtos,
                ParleyServerJsonContext.Default.IReadOnlyListPtySessionInfoDto);
        });

        v1.MapPost("/pty/sessions", async Task<IResult> (HttpContext ctx) =>
        {
            CreatePtySessionRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyServerJsonContext.Default.CreatePtySessionRequest).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(request.VaultId))
            {
                throw new ParleyValidationException("Field 'vault_id' is required.");
            }

            ParleyPaths.ValidateIdentifier(request.VaultId, "vault_id");

            VaultRegistrationEntry? vault = await workspaceService.GetVaultAsync(request.VaultId, ctx.RequestAborted).ConfigureAwait(false);

            if (vault is null)
            {
                throw new ParleyNotFoundException($"Vault '{request.VaultId}' is not registered.", "vault_not_found");
            }

            string vaultRoot = Path.GetFullPath(vault.CanonicalPath);
            string workingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? vaultRoot
                : Path.GetFullPath(Path.Combine(vaultRoot, request.WorkingDirectory));
            StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.TrimEndingDirectorySeparator(workingDirectory), Path.TrimEndingDirectorySeparator(vaultRoot), pathComparison))
            {
                workingDirectory = ParleyPaths.EnsureInsideRoot(vaultRoot, workingDirectory);
            }

            IPtySession session = await ptyManager.CreateSessionAsync(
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
                CreatedAtUtc = session.CreatedAtUtc
            };

            return Results.Json(created, ParleyServerJsonContext.Default.PtySessionInfoDto, statusCode: StatusCodes.Status201Created);
        });

        v1.MapDelete("/pty/sessions/{sessionId}", async Task<IResult> (string sessionId, HttpContext ctx) =>
        {
            bool terminated = await ptyManager.TerminateSessionAsync(sessionId, ctx.RequestAborted).ConfigureAwait(false);

            if (!terminated)
            {
                throw new ParleyNotFoundException($"PTY session '{sessionId}' was not found.", "pty_session_not_found");
            }

            return Results.Json(new OkStatusResponse { Ok = true }, ParleyServerJsonContext.Default.OkStatusResponse);
        });

        v1.MapPost("/pty/sessions/{sessionId}/inject", async Task<IResult> (string sessionId, HttpContext ctx) =>
        {
            InjectPtyPromptRequest request = await ReadJsonBodyAsync(
                ctx,
                ParleyServerJsonContext.Default.InjectPtyPromptRequest).ConfigureAwait(false);

            IPtySession? session = ptyManager.GetSession(sessionId);

            if (session is null)
            {
                throw new ParleyNotFoundException($"PTY session '{sessionId}' was not found.", "pty_session_not_found");
            }

            if (!session.IsRunning)
            {
                throw new ParleyConflictException($"PTY session '{sessionId}' is not running.");
            }

            await session.InjectPromptAsync(request.PromptText, request.AutoSubmit, ctx.RequestAborted).ConfigureAwait(false);

            return Results.Json(new OkStatusResponse { Ok = true }, ParleyServerJsonContext.Default.OkStatusResponse);
        });

        v1.Map("/pty/{sessionId}/stream", async (string sessionId, HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                throw new ParleyValidationException("Endpoint '/v1/pty/{sessionId}/stream' requires a WebSocket upgrade request.");
            }

            IPtySession? session = ptyManager.GetSession(sessionId);

            if (session is null)
            {
                throw new ParleyNotFoundException($"PTY session '{sessionId}' was not found.", "pty_session_not_found");
            }

            bool replay = ParseBoolQuery(ctx.Request.Query["replay"].FirstOrDefault());

            string? subProtocol = ctx.Items.TryGetValue(LoopbackAuthMiddleware.SelectedWsProtocolItemKey, out object? selectedObj) ? selectedObj as string : null;

            using WebSocket ws = subProtocol is not null ? await ctx.WebSockets.AcceptWebSocketAsync(subProtocol).ConfigureAwait(false) : await ctx.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);

            using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                ctx.RequestAborted,
                app.Lifetime.ApplicationStopping);

            await PtyWebSocketHandler.HandleAsync(ws, session, replay, linkedCts.Token).ConfigureAwait(false);
        });

        v1.Map("/events", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                throw new ParleyValidationException("Endpoint '/v1/events' requires a WebSocket upgrade request.");
            }

            string? vaultId = ctx.Request.Query["vault_id"].FirstOrDefault();

            if (string.IsNullOrWhiteSpace(vaultId))
            {
                throw new ParleyValidationException("Query parameter 'vault_id' is required.");
            }

            ParleyPaths.ValidateIdentifier(vaultId, "vault_id");
            VaultRegistrationEntry? registeredVault = await workspaceService.GetVaultAsync(vaultId, ctx.RequestAborted).ConfigureAwait(false);

            if (registeredVault is null)
            {
                throw new ParleyNotFoundException($"Vault '{vaultId}' is not registered.", "vault_not_found");
            }

            long? sinceSeq = null;
            string? sinceRaw = ctx.Request.Query["since_seq"].FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(sinceRaw))
            {
                if (!long.TryParse(sinceRaw, out long parsedSeq) || parsedSeq < 0)
                {
                    throw new ParleyValidationException("Query parameter 'since_seq' must be a non-negative integer.");
                }

                sinceSeq = parsedSeq;
            }

            string? subProtocol = ctx.Items.TryGetValue(LoopbackAuthMiddleware.SelectedWsProtocolItemKey, out object? selectedObj) ? selectedObj as string : null;

            using WebSocket ws = subProtocol is not null ? await ctx.WebSockets.AcceptWebSocketAsync(subProtocol).ConfigureAwait(false) : await ctx.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);

            using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                ctx.RequestAborted,
                app.Lifetime.ApplicationStopping);

            await eventHub.HandleWebSocketAsync(ws, vaultId, sinceSeq, linkedCts.Token).ConfigureAwait(false);
        });
    }

    private static async Task<T> ReadJsonBodyAsync<T>(
        HttpContext context,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            T? payload = await JsonSerializer.DeserializeAsync(context.Request.Body, typeInfo, context.RequestAborted).ConfigureAwait(false);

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

    private static bool ParseBoolQuery(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "1", StringComparison.Ordinal);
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

    private static (int StatusCode, ErrorResponse Error) MapException(Exception ex)
    {
        return ex switch
        {
            ParleyValidationException pve => (StatusCodes.Status400BadRequest, new ErrorResponse { Error = pve.Message, Code = pve.Code }),
            ParleyNotFoundException pnfe => (StatusCodes.Status404NotFound, new ErrorResponse { Error = pnfe.Message, Code = pnfe.Code }),
            ParleyConflictException pce => (StatusCodes.Status409Conflict, new ErrorResponse { Error = pce.Message, Code = pce.Code }),
            ParleyException pe => (StatusCodes.Status400BadRequest, new ErrorResponse { Error = pe.Message, Code = pe.Code }),
            ArgumentException ae => (StatusCodes.Status400BadRequest, new ErrorResponse { Error = ae.Message, Code = "validation_error" }),
            FormatException fe => (StatusCodes.Status400BadRequest, new ErrorResponse { Error = fe.Message, Code = "validation_error" }),
            KeyNotFoundException knf => (StatusCodes.Status404NotFound, new ErrorResponse { Error = knf.Message, Code = "not_found" }),
            FileNotFoundException fnf => (StatusCodes.Status404NotFound, new ErrorResponse { Error = fnf.Message, Code = "not_found" }),
            DirectoryNotFoundException dnf => (StatusCodes.Status404NotFound, new ErrorResponse { Error = dnf.Message, Code = "not_found" }),
            InvalidOperationException ioe => (StatusCodes.Status409Conflict, new ErrorResponse { Error = ioe.Message, Code = "conflict" }),
            _ => (StatusCodes.Status500InternalServerError, new ErrorResponse { Error = ex.Message, Code = "internal_error" })
        };
    }

    private static int ResolveBoundPort(WebApplication app)
    {
        IServer server = app.Services.GetRequiredService<IServer>();
        IServerAddressesFeature? addresses = server.Features.Get<IServerAddressesFeature>();

        if (addresses is not null)
        {
            foreach (string address in addresses.Addresses)
            {
                if (Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) && uri.Port > 0)
                {
                    return uri.Port;
                }
            }
        }

        throw new InvalidOperationException("Failed to determine bound Kestrel port.");
    }

    public static string GetBinaryVersion()
    {
        Assembly asm = typeof(ParleyServerApp).Assembly;
        string? infoVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            int plusIdx = infoVersion.IndexOf('+');

            return plusIdx > 0 ? infoVersion[..plusIdx] : infoVersion;
        }

        return asm.GetName().Version?.ToString(3) ?? "0.1.0";
    }
}

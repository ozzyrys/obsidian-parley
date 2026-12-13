using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Parley.Core.Services;
using Parley.Pty;
using Parley.Server.Events;
using Parley.Server.Models;

namespace Parley.Server.Runtime;

public sealed class IdleMonitorService(
    DomainEventHub eventHub,
    IPtyManager ptyManager,
    ParleyServerOptions options,
    IHostApplicationLifetime lifetime,
    ServerLifecycleState lifecycleState,
    IParleyWorkspaceService workspaceService) : BackgroundService
{
    /// <summary>
    /// Hard cap for drain mode: the daemon stops this long after UI absence even when
    /// pending agent work still exists.
    /// </summary>
    public static readonly TimeSpan DrainAbsenceCap = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Throttle for the drain-mode pending-agent scan: at most one vault-wide disk walk
    /// per interval while inside the stoppable window; the last count is reused between walks.
    /// </summary>
    private static readonly TimeSpan DrainScanInterval = TimeSpan.FromSeconds(5);

    private long lastActiveTimestamp = Stopwatch.GetTimestamp();
    private int activeHttpRequests;

    public void BeginRequest()
    {
        Interlocked.Increment(ref activeHttpRequests);
        RecordActivity();
    }

    public void EndRequest()
    {
        Interlocked.Decrement(ref activeHttpRequests);
        RecordActivity();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idleTimeout = options.EffectiveIdleTimeout;

        if (idleTimeout <= TimeSpan.Zero || idleTimeout == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        var pollInterval = TimeSpan.FromMilliseconds(
            Math.Clamp(idleTimeout.TotalMilliseconds / 4.0, 50.0, 1000.0));

        using PeriodicTimer timer = new(pollInterval);

        // A daemon that never sees a UI client counts as absent from monitor start.
        long? uiAbsentSinceTicks = Stopwatch.GetTimestamp();
        long? lastDrainScanTicks = null;
        var lastPendingAgentCount = 0;

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            var uiClientCount = eventHub.UiClientCount;

            if (uiClientCount > 0)
            {
                uiAbsentSinceTicks = null;
                lastDrainScanTicks = null; // UI is back; next absence gets a fresh scan
            }
            else
            {
                uiAbsentSinceTicks ??= Stopwatch.GetTimestamp();
            }

            var mode = lifecycleState.Mode;

            if (mode == Lifecycle.Persistent)
            {
                if (HasActiveLiveness())
                {
                    RecordActivity();
                    continue;
                }

                var lastTicks = Volatile.Read(ref lastActiveTimestamp);

                if (Stopwatch.GetElapsedTime(lastTicks) < idleTimeout)
                {
                    continue;
                }

                lifetime.StopApplication();
                return;
            }

            // Kill/drain: UI absence drives the stop decision; HTTP/PTY liveness is ignored.
            if (uiAbsentSinceTicks is null)
            {
                continue;
            }

            var elapsedSinceUiAbsence = Stopwatch.GetElapsedTime(uiAbsentSinceTicks.Value);

            // The pending-agent scan only matters for drain inside the stoppable window
            // (idle timeout elapsed, hard cap not yet reached); skip the disk walk otherwise.
            var pendingAgentCount = 0;

            if (mode == Lifecycle.Drain
                && elapsedSinceUiAbsence >= idleTimeout
                && elapsedSinceUiAbsence < DrainAbsenceCap)
            {
                if (lastDrainScanTicks is null
                    || Stopwatch.GetElapsedTime(lastDrainScanTicks.Value) >= DrainScanInterval)
                {
                    try
                    {
                        lastPendingAgentCount = await workspaceService.CountPendingAgentThreadsAsync(stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception)
                    {
                        // Count indeterminate: assume work exists so we never stop early; the cap still applies.
                        lastPendingAgentCount = 1;
                    }

                    lastDrainScanTicks = Stopwatch.GetTimestamp();
                }

                pendingAgentCount = lastPendingAgentCount;
            }

            if (ShouldStop(mode, uiClientCount, pendingAgentCount, elapsedSinceUiAbsence, idleTimeout, DrainAbsenceCap))
            {
                lifetime.StopApplication();
                return;
            }
        }
    }

    /// <summary>
    /// Pure stop decision. Persistent mode is decided by the liveness loop above
    /// (HasActiveLiveness + activity idle timer) and never stops through this function.
    /// Kill/drain decisions are driven purely by UI-client absence:
    /// kill stops once the idle timeout elapsed without UI clients; drain stops once the
    /// idle timeout elapsed with no pending agent threads anywhere, or once the hard cap
    /// elapsed regardless of pending work.
    /// </summary>
    public static bool ShouldStop(
        Lifecycle mode,
        int uiClientCount,
        int pendingAgentThreadCount,
        TimeSpan? elapsedSinceUiAbsence,
        TimeSpan idleTimeout,
        TimeSpan drainAbsenceCap)
    {
        if (mode == Lifecycle.Persistent)
        {
            return false;
        }

        if (uiClientCount > 0 || elapsedSinceUiAbsence is null)
        {
            return false;
        }

        var elapsed = elapsedSinceUiAbsence.Value;

        if (mode == Lifecycle.Kill)
        {
            return elapsed >= idleTimeout;
        }

        if (elapsed >= drainAbsenceCap)
        {
            return true;
        }

        return pendingAgentThreadCount == 0 && elapsed >= idleTimeout;
    }

    private void RecordActivity() => Volatile.Write(ref lastActiveTimestamp, Stopwatch.GetTimestamp());

    private bool HasActiveLiveness()
    {
        if (Volatile.Read(ref activeHttpRequests) > 0 || eventHub.ActiveWebSocketCount > 0)
        {
            return true;
        }

        var sessions = ptyManager.ListSessions();

        return sessions.Any(t => t.IsRunning);
    }
}

using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Parley.Pty;
using Parley.Server.Events;
using Parley.Server.Models;

namespace Parley.Server.Runtime;

public sealed class IdleMonitorService(DomainEventHub eventHub, IPtyManager ptyManager, ParleyServerOptions options, IHostApplicationLifetime lifetime) : BackgroundService
{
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

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (HasActiveLiveness())
            {
                RecordActivity();
                continue;
            }

            var lastTicks = Volatile.Read(ref lastActiveTimestamp);
            var idleDuration = Stopwatch.GetElapsedTime(lastTicks);

            if (idleDuration < idleTimeout)
            {
                continue;
            }

            lifetime.StopApplication();

            return;
        }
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

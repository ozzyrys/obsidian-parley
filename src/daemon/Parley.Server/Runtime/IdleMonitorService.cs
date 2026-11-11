using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Parley.Pty;
using Parley.Server.Events;

namespace Parley.Server.Runtime;

public sealed class IdleMonitorService(
    DomainEventHub eventHub,
    IPtyManager ptyManager,
    ParleyServerOptions options,
    IHostApplicationLifetime lifetime) : BackgroundService
{
    private long _lastActiveTimestamp = Stopwatch.GetTimestamp();
    private int _activeHttpRequests;

    public void BeginRequest()
    {
        Interlocked.Increment(ref _activeHttpRequests);
        RecordActivity();
    }

    public void EndRequest()
    {
        Interlocked.Decrement(ref _activeHttpRequests);
        RecordActivity();
    }

    public void RecordActivity()
    {
        Volatile.Write(ref _lastActiveTimestamp, Stopwatch.GetTimestamp());
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        TimeSpan idleTimeout = options.EffectiveIdleTimeout;
        if (idleTimeout <= TimeSpan.Zero || idleTimeout == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        TimeSpan pollInterval = TimeSpan.FromMilliseconds(
            Math.Clamp(idleTimeout.TotalMilliseconds / 4.0, 50.0, 1000.0));

        using PeriodicTimer timer = new(pollInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (HasActiveLiveness())
            {
                RecordActivity();
                continue;
            }

            long lastTicks = Volatile.Read(ref _lastActiveTimestamp);
            TimeSpan idleDuration = Stopwatch.GetElapsedTime(lastTicks);
            if (idleDuration >= idleTimeout)
            {
                lifetime.StopApplication();
                return;
            }
        }
    }

    private bool HasActiveLiveness()
    {
        if (Volatile.Read(ref _activeHttpRequests) > 0 || eventHub.ActiveWebSocketCount > 0)
        {
            return true;
        }

        IReadOnlyList<IPtySession> sessions = ptyManager.ListSessions();
        for (int i = 0; i < sessions.Count; i++)
        {
            if (sessions[i].IsRunning)
            {
                return true;
            }
        }

        return false;
    }
}

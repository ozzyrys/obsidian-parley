using Parley.Server.Models;
using Parley.Server.Runtime;
using Xunit;

namespace Parley.Daemon.UnitTests;

public sealed class IdleMonitorStopDecisionTests
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Cap = IdleMonitorService.DrainAbsenceCap;

    [Fact]
    public void DrainAbsenceCap_IsTenMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), Cap);
    }

    [Fact]
    public void Kill_StopsExactlyAtIdleTimeout_WhenUiAbsent()
    {
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Kill, 0, 0, IdleTimeout - TimeSpan.FromMilliseconds(1), IdleTimeout, Cap));
        Assert.True(IdleMonitorService.ShouldStop(Lifecycle.Kill, 0, 0, IdleTimeout, IdleTimeout, Cap));
        Assert.True(IdleMonitorService.ShouldStop(Lifecycle.Kill, 0, 0, IdleTimeout * 2, IdleTimeout, Cap));
    }

    [Fact]
    public void Kill_IgnoresPendingAgentWork()
    {
        Assert.True(IdleMonitorService.ShouldStop(Lifecycle.Kill, 0, pendingAgentThreadCount: 5, IdleTimeout, IdleTimeout, Cap));
    }

    [Fact]
    public void Kill_NeverStops_WhileUiClientPresent()
    {
        // UI presence forces elapsed to null; a stale non-null elapsed must not fire either.
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Kill, 1, 0, null, IdleTimeout, Cap));
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Kill, 1, 0, TimeSpan.FromHours(2), IdleTimeout, Cap));
    }

    [Fact]
    public void Kill_NeverStops_WhenUiAbsenceUnknown()
    {
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Kill, 0, 0, elapsedSinceUiAbsence: null, IdleTimeout, Cap));
    }

    [Fact]
    public void Drain_StopsAtIdleTimeout_OnlyWhenNoPendingWork()
    {
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Drain, 0, 0, IdleTimeout - TimeSpan.FromMilliseconds(1), IdleTimeout, Cap));
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Drain, 0, 1, IdleTimeout, IdleTimeout, Cap));
        Assert.True(IdleMonitorService.ShouldStop(Lifecycle.Drain, 0, 0, IdleTimeout, IdleTimeout, Cap));
    }

    [Fact]
    public void Drain_HardCapFires_EvenWithPendingWork()
    {
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Drain, 0, 3, Cap - TimeSpan.FromMilliseconds(1), IdleTimeout, Cap));
        Assert.True(IdleMonitorService.ShouldStop(Lifecycle.Drain, 0, 3, Cap, IdleTimeout, Cap));
        Assert.True(IdleMonitorService.ShouldStop(Lifecycle.Drain, 0, 3, Cap * 2, IdleTimeout, Cap));
    }

    [Fact]
    public void Drain_NeverStops_WhileUiClientPresent_EvenPastCap()
    {
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Drain, 1, 0, TimeSpan.FromHours(5), IdleTimeout, Cap));
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Drain, 1, 0, null, IdleTimeout, Cap));
    }

    [Fact]
    public void Persistent_NeverStopsViaDecisionFunction()
    {
        // Persistent stops are owned by the liveness loop (HasActiveLiveness + activity idle);
        // the decision function must never fire for it.
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Persistent, 0, 0, TimeSpan.FromHours(24), IdleTimeout, Cap));
        Assert.False(IdleMonitorService.ShouldStop(Lifecycle.Persistent, 0, 5, null, IdleTimeout, Cap));
    }
}
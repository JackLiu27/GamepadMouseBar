using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>
/// Regression (JackPC, 2026-12-31): the service log said "input service health: Synced (scm Running,
/// sync InSync ...)" while every pc_status said service_state=not_installed. InputServiceInstaller's
/// caches were stamped long.MinValue = "never", and <c>now - long.MinValue</c> wraps negative in
/// unchecked arithmetic, so the cache always looked fresh and returned its default
/// (Status() = NotInstalled, IsRunningCached() = false). The caches are now TickCache (null = never).
/// </summary>
public class InputServiceCacheTests
{
    [Fact]
    public void OldSentinelExpression_Overflowed_ThisIsTheBug()
    {
        long now = 12_345_678; // Environment.TickCount64 a few hours after boot
        long age = unchecked(now - long.MinValue);
        Assert.True(age < 0, "now - long.MinValue wraps to a negative number");
        Assert.True(age < 1000, "so the old freshness test claimed the never-filled cache was fresh");
        Assert.False(TickCache<int>.IsFresh(long.MinValue, now, 1000), "the new check never wraps");
    }

    [Fact]
    public void NeverStamped_IsStale_FirstCallReachesTheSource()
    {
        var cache = new TickCache<InputServiceStatus>(1000);
        foreach (long now in new[] { 0L, 1L, 999L, 12_345_678L, long.MaxValue })
            Assert.False(cache.TryGet(now, out _), $"now={now}");
    }

    [Fact]
    public void FreshForMaxAge_ThenStale()
    {
        var cache = new TickCache<bool>(2000);
        cache.Set(true, 10_000);
        Assert.True(cache.TryGet(10_000, out bool v) && v);
        Assert.True(cache.TryGet(11_999, out v) && v);
        Assert.False(cache.TryGet(12_000, out _), "exactly max age is stale");
        Assert.False(cache.TryGet(9_999, out _), "a stamp in the future is never trusted");
    }

    [Fact]
    public void Invalidate_DoesNotReintroduceTheStuckDefault()
    {
        // InputServiceMonitor.Publish invalidates after every background check: the next Status()
        // must ask the SCM again, not hand back default(InputServiceStatus) = NotInstalled.
        var cache = new TickCache<InputServiceStatus>(1000);
        var synced = new InputServiceStatus(InputServiceState.Running, InputServiceHealth.Synced, false);
        cache.Set(synced, 5_000);
        Assert.True(cache.TryGet(5_100, out var got) && got == synced);
        cache.Invalidate();
        Assert.False(cache.TryGet(5_100, out _));
        Assert.False(cache.TryGet(long.MaxValue, out _));
        cache.Set(synced, 5_200);
        Assert.True(cache.TryGet(5_300, out got) && got.Health == InputServiceHealth.Synced);
    }

    [Theory]
    [InlineData(long.MinValue, long.MaxValue, 1000, false)]
    [InlineData(long.MinValue, long.MinValue, 1000, true)]
    [InlineData(long.MaxValue - 5, long.MaxValue, 1000, true)]
    [InlineData(-10L, 10L, 1000, true)]
    [InlineData(0L, 10L, 0, false)]
    [InlineData(0L, 10L, -5, false)]
    public void IsFresh_ExtremeStamps_NeverWrap(long at, long now, long maxAge, bool fresh) =>
        Assert.Equal(fresh, TickCache<int>.IsFresh(at, now, maxAge));

    [Fact]
    public void SyncedRunningService_ReportsOkInPcStatus()
    {
        // The JackPC state: SCM Running, monitor saw Running + InSync, worker answers Ping.
        var status = InputServiceHealthPolicy.Status(InputServiceState.Running, InputServiceState.Running,
            ServiceSyncState.InSync, monitorWorkerAlive: true, updating: false, incompatible: false);
        Assert.Equal(InputServiceHealth.Synced, status.Health);
        Assert.Equal(InputServiceState.Running, status.State);
        Assert.False(status.NeedsUpdate);

        var cache = new TickCache<InputServiceStatus>(1000);
        cache.Set(status, 100);
        Assert.True(cache.TryGet(500, out var cached));
        var packet = EdgeRelayPcStatus.Build(new PcHealth(0, true, cached.Health, "2.0.1", 2), 1, false, "JACKPC", 1, 1735500000);
        Assert.Equal("ok", packet.ServiceState);
    }

    [Fact]
    public void RunningService_BuildNotYetVerified_IsAlsoOk()
    {
        var status = InputServiceHealthPolicy.Status(InputServiceState.Running, InputServiceState.Unknown,
            ServiceSyncState.Unknown, monitorWorkerAlive: null, updating: false, incompatible: false);
        Assert.Equal(InputServiceHealth.Running, status.Health);
        Assert.Equal("ok", EdgeRelayPcStatus.ServiceState(status.Health));
    }

    [Fact]
    public void Status_WorkerLivenessOnlyCountsWhenTheMonitorSawRunning()
    {
        // Monitor still says Stopped (stale) while the SCM says Running: a dead-worker reading from the
        // monitor's last check must not mark the fresh Running service as NotResponding.
        var s = InputServiceHealthPolicy.Status(InputServiceState.Running, InputServiceState.Stopped,
            ServiceSyncState.InSync, monitorWorkerAlive: false, updating: false, incompatible: false);
        Assert.Equal(InputServiceHealth.Synced, s.Health);
        var dead = InputServiceHealthPolicy.Status(InputServiceState.Running, InputServiceState.Running,
            ServiceSyncState.InSync, monitorWorkerAlive: false, updating: false, incompatible: false);
        Assert.Equal(InputServiceHealth.NotResponding, dead.Health);
        Assert.Equal("degraded", EdgeRelayPcStatus.ServiceState(dead.Health));
    }

    [Fact]
    public void Status_NotInstalledIgnoresStaleSync()
    {
        var s = InputServiceHealthPolicy.Status(InputServiceState.NotInstalled, InputServiceState.Running,
            ServiceSyncState.Differs, monitorWorkerAlive: true, updating: false, incompatible: false);
        Assert.Equal(InputServiceHealth.NotInstalled, s.Health);
        Assert.Equal("not_installed", EdgeRelayPcStatus.ServiceState(s.Health));
    }
}

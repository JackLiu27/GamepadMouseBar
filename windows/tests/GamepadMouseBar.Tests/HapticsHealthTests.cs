using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>HD haptics resilience policy. Same scenarios as Tests/macos/main.swift.</summary>
public class HapticsHealthTests
{
    static HapticsModeKeeper Asserted(double at)
    {
        var k = new HapticsModeKeeper();
        Assert.Equal(HapticsAssertReason.Initial, k.BeforePulse(at));
        k.Asserted(at, ok: true);
        return k;
    }

    [Fact]
    public void Keeper_FirstPulse_IsInitial_StandaloneNeverFirst()
    {
        var k = new HapticsModeKeeper();
        Assert.Null(k.Standalone(0));
        Assert.Equal(HapticsAssertReason.Initial, k.BeforePulse(0));
        k.Asserted(0, ok: true);
        Assert.True(k.HasAsserted);
    }

    [Fact]
    public void Keeper_RapidClicks_AreThrottledToOncePerSecond()
    {
        var k = Asserted(10);
        int reports = 0;
        for (double t = 10.05; t < 13; t += 0.05)   // 20 clicks per second for 3 s
        {
            if (k.BeforePulse(t) is not null) { reports++; k.Asserted(t, ok: true); }
        }
        Assert.InRange(reports, 2, 3);
        // Every re-assert was a refresh, never an idle gap.
        Assert.Equal(HapticsAssertReason.Refresh, new Func<HapticsAssertReason?>(() =>
        {
            var kk = Asserted(0);
            kk.BeforePulse(0.5);
            return kk.BeforePulse(1.2);
        })());
    }

    [Fact]
    public void Keeper_DictationEnd_BypassesThrottle_ButNotTheFloor()
    {
        var k = Asserted(10);
        Assert.Null(k.BeforePulse(10.3));
        k.Note(HapticsAssertReason.DictationEnded);
        Assert.Null(k.Standalone(10.05));   // < 100 ms after the last report
        Assert.Equal(HapticsAssertReason.DictationEnded, k.Standalone(10.4));
        k.Asserted(10.4, ok: true);
        Assert.Null(k.Standalone(10.5));    // satisfied
        Assert.Null(k.BeforePulse(10.6));   // and the next pulse inside the throttle sends nothing
    }

    [Fact]
    public void Keeper_PassthroughEnd_And_Reopen_AreEvents()
    {
        var k = Asserted(0);
        k.Note(HapticsAssertReason.PassthroughEnded);
        Assert.Equal(HapticsAssertReason.PassthroughEnded, k.BeforePulse(0.2));
        k.Asserted(0.2, ok: true);
        k.Note(HapticsAssertReason.OutputReopened);
        Assert.Equal(HapticsAssertReason.OutputReopened, k.BeforePulse(0.4));
        Assert.True(HapticsAssertReason.Recovery.IsEvent());
        Assert.False(HapticsAssertReason.Refresh.IsEvent());
        Assert.False(HapticsAssertReason.Notice.IsEvent());
    }

    [Fact]
    public void Keeper_IdleGap_ReassertsBeforePulse()
    {
        var k = Asserted(0);
        Assert.Null(k.BeforePulse(0.5));
        Assert.Equal(HapticsAssertReason.IdleGap, k.BeforePulse(0.5 + HapticsModeKeeper.IdleGap + 0.1));
    }

    [Fact]
    public void Keeper_SpuriousNotice_IsThrottled()
    {
        var k = Asserted(0);
        k.Note(HapticsAssertReason.Notice);
        Assert.Null(k.Standalone(0.5));
        Assert.Equal(HapticsAssertReason.Notice, k.Standalone(1.1));
        k.Asserted(1.1, ok: true);
        Assert.Null(k.Standalone(5));   // notice consumed, no pulse: nothing to do
    }

    [Fact]
    public void Keeper_FailedWrite_RetriesAtMostOncePerSecond_KeepsEventPending()
    {
        var k = Asserted(0);
        k.Note(HapticsAssertReason.DictationEnded);
        Assert.Equal(HapticsAssertReason.DictationEnded, k.Standalone(0.5));
        k.Asserted(0.5, ok: false);
        Assert.Null(k.Standalone(0.9));
        Assert.Equal(HapticsAssertReason.DictationEnded, k.Standalone(1.6));
        var fresh = new HapticsModeKeeper();
        fresh.BeforePulse(0);
        fresh.Asserted(0, ok: false);
        Assert.Null(fresh.BeforePulse(0.5));
        Assert.Equal(HapticsAssertReason.Initial, fresh.BeforePulse(1.2));
    }

    [Fact]
    public void Backoff_GrowsAndCaps_SucceededResets()
    {
        var b = new HapticsRetryBackoff();
        Assert.True(b.CanAttempt(0));
        Assert.Equal(1, b.Failed(0));
        Assert.False(b.CanAttempt(0.5));
        Assert.True(b.CanAttempt(1.0));
        Assert.Equal(2, b.Failed(1));
        Assert.Equal(4, b.Failed(3));
        for (int i = 0; i < 10; i++) b.Failed(10);
        Assert.Equal(HapticsRetryBackoff.MaxDelay, b.RetryAt - 10);
        b.Succeeded();
        Assert.True(b.CanAttempt(10));
        Assert.Equal(0, b.Failures);
    }

    [Fact]
    public void RateGate_CountsSuppressed()
    {
        var g = new HapticsRateGate(2);
        Assert.True(g.Allow(0, out int s0)); Assert.Equal(0, s0);
        Assert.False(g.Allow(0.5, out _));
        Assert.False(g.Allow(1.5, out _));
        Assert.True(g.Allow(2.1, out int s1)); Assert.Equal(2, s1);
    }

    [Fact]
    public void Watchdog_DetectsFaults()
    {
        Assert.Null(HapticsOutputHealth.Fault(new HapticsOutputProbe()));
        Assert.Equal(HapticsOutputFault.DeviceGone, HapticsOutputHealth.Fault(new HapticsOutputProbe(DeviceAlive: false)));
        Assert.Equal(HapticsOutputFault.FormatChanged, HapticsOutputHealth.Fault(new HapticsOutputProbe(ChannelsMatch: false)));
        Assert.Equal(HapticsOutputFault.StartFailed, HapticsOutputHealth.Fault(new HapticsOutputProbe(StartOk: false)));
        Assert.Equal(HapticsOutputFault.NotRunning, HapticsOutputHealth.Fault(new HapticsOutputProbe(ReportedRunning: false)));
        // Stalled: running, window elapsed, no progress.
        Assert.Equal(HapticsOutputFault.Stalled, HapticsOutputHealth.Fault(new HapticsOutputProbe(ProgressAtQueue: 7, ProgressNow: 7, Elapsed: 0.4)));
        Assert.Null(HapticsOutputHealth.Fault(new HapticsOutputProbe(ProgressAtQueue: 7, ProgressNow: 7, Elapsed: 0.1)));
        Assert.Null(HapticsOutputHealth.Fault(new HapticsOutputProbe(ProgressAtQueue: 7, ProgressNow: 30, Elapsed: 0.4)));
        // Idle-stopped output is not a stall.
        Assert.Null(HapticsOutputHealth.Fault(new HapticsOutputProbe(ClaimedRunning: false, ProgressAtQueue: 7, ProgressNow: 7, Elapsed: 5)));
    }

    [Fact]
    public void Watchdog_LevelRule()
    {
        Assert.True(HapticsOutputHealth.LevelNeedsRestore(true, 0.8));
        Assert.True(HapticsOutputHealth.LevelNeedsRestore(false, 0));
        Assert.False(HapticsOutputHealth.LevelNeedsRestore(false, 0.3));
        Assert.False(HapticsOutputHealth.LevelNeedsRestore(null, null));
        Assert.InRange(HapticsOutputHealth.RestoreVolume, 0.2, 1.0);
    }

    [Fact]
    public void Policy_ConstantsMatch_macOS()
    {
        Assert.Equal(1.0, HapticsModeKeeper.RefreshInterval);
        Assert.Equal(3.0, HapticsModeKeeper.IdleGap);
        Assert.Equal(0.1, HapticsModeKeeper.EventFloor);
        Assert.Equal(0.35, HapticsOutputHealth.StallWindow);
        Assert.Equal(2.0, HapticsOutputHealth.RecoveryInterval);
        Assert.Equal("dictationEnded", HapticsAssertReason.DictationEnded.Name());
        Assert.Equal("outputReopened", HapticsAssertReason.OutputReopened.Name());
    }
}

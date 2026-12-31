using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class BindRetryTests
{
    [Fact]
    public void Schedule_Is1_2_5_ThenCapsAt10()
    {
        Assert.Equal(1, BindRetrySchedule.DelaySeconds(0));
        Assert.Equal(2, BindRetrySchedule.DelaySeconds(1));
        Assert.Equal(5, BindRetrySchedule.DelaySeconds(2));
        Assert.Equal(10, BindRetrySchedule.DelaySeconds(3));
        Assert.Equal(10, BindRetrySchedule.DelaySeconds(4));
        Assert.Equal(10, BindRetrySchedule.DelaySeconds(int.MaxValue));
        Assert.Equal(1, BindRetrySchedule.DelaySeconds(-5));
        Assert.Equal(10000, BindRetrySchedule.DelayMs(99));
    }

    [Fact]
    public void Schedule_IsMonotonicAndBounded()
    {
        double prev = 0;
        for (int i = 0; i < 50; i++)
        {
            double d = BindRetrySchedule.DelaySeconds(i);
            Assert.True(d >= prev);
            Assert.InRange(d, 1, 10);
            prev = d;
        }
    }
}

public class RateLimiterTests
{
    [Fact]
    public void AllowsOncePerInterval_AndCountsSuppressed()
    {
        var r = new RateLimiter(10);
        Assert.True(r.TryAcquire(0, out int s0));
        Assert.Equal(0, s0);
        Assert.False(r.TryAcquire(1));
        Assert.False(r.TryAcquire(9.9));
        Assert.True(r.TryAcquire(10, out int s1));
        Assert.Equal(2, s1);
    }

    [Fact]
    public void ClockGoingBackwards_DoesNotSilenceForever()
    {
        var r = new RateLimiter(60);
        Assert.True(r.TryAcquire(1000));
        Assert.True(r.TryAcquire(5)); // resume / time sync moved the clock back
    }

    [Fact]
    public void Synchronized_IsThreadSafe()
    {
        var r = RateLimiter.Synchronized(1e9);
        int granted = 0;
        Parallel.For(0, 1000, _ => { if (r.TryAcquire(1)) Interlocked.Increment(ref granted); });
        Assert.Equal(1, granted);
    }
}

public class TickFailurePolicyTests
{
    [Fact]
    public void FirstFailure_IsLogged_NoRecovery()
    {
        var p = new TickFailurePolicy();
        var a = p.OnFailure("boom", 0);
        Assert.True(a.Log);
        Assert.False(a.Recover);
        Assert.Equal(1, p.Consecutive);
    }

    [Fact]
    public void SameMessage_IsRateLimited_NewMessageLogsAtOnce()
    {
        var p = new TickFailurePolicy();
        p.OnFailure("boom", 0);
        Assert.False(p.OnFailure("boom", 0.001).Log);
        Assert.True(p.OnFailure("other", 0.002).Log);
        var later = p.OnFailure("other", 0.002 + TickFailurePolicy.SameMessageLogSeconds);
        Assert.True(later.Log);
    }

    [Fact]
    public void HundredConsecutiveFailures_Recover_AndNotify()
    {
        var p = new TickFailurePolicy();
        TickFailureAction a = default;
        int recoveredAt = -1;
        for (int i = 1; i <= TickFailurePolicy.RecoverAfterConsecutive; i++)
        {
            a = p.OnFailure("boom", i * 0.001);
            if (a.Recover && recoveredAt < 0) recoveredAt = i;
        }
        Assert.Equal(TickFailurePolicy.RecoverAfterConsecutive, recoveredAt);
        Assert.True(a.Recover);
        Assert.True(a.Notify);
        Assert.Equal(1, p.TotalRecoveries);
        Assert.Equal(0, p.Consecutive); // a fresh streak starts
    }

    [Fact]
    public void SlowPersistentFailures_RecoverAfterAboutOneSecond()
    {
        // The idle loop ticks at 250 Hz, a slow failing tick may take longer: time counts too.
        var p = new TickFailurePolicy();
        Assert.False(p.OnFailure("boom", 0).Recover);
        Assert.False(p.OnFailure("boom", 0.5).Recover);
        Assert.True(p.OnFailure("boom", 1.0).Recover);
    }

    [Fact]
    public void SuccessfulTick_ResetsTheStreak()
    {
        var p = new TickFailurePolicy();
        for (int i = 0; i < TickFailurePolicy.RecoverAfterConsecutive - 1; i++) p.OnFailure("boom", i * 0.001);
        p.OnSuccess();
        Assert.Equal(0, p.Consecutive);
        Assert.False(p.OnFailure("boom", 0.2).Recover);
    }

    [Fact]
    public void IntermittentFailures_NeverRecover()
    {
        // One failing tick between good ones is logged, not escalated.
        var p = new TickFailurePolicy();
        for (int i = 0; i < 10000; i++)
        {
            Assert.False(p.OnFailure("flaky", i * 0.002).Recover);
            p.OnSuccess();
        }
    }

    [Fact]
    public void ForeverFailing_RecoversRepeatedly_ButThrottled_AndNotifiesRarely()
    {
        var p = new TickFailurePolicy();
        int recoveries = 0, notices = 0;
        // 120 s of a tick that always throws, at 1000 Hz.
        for (int i = 0; i < 120000; i++)
        {
            var a = p.OnFailure("boom", i * 0.001);
            if (a.Recover) recoveries++;
            if (a.Notify) notices++;
        }
        Assert.InRange(recoveries, 120 / (int)TickFailurePolicy.MinSecondsBetweenRecoveries - 1, 120 / (int)TickFailurePolicy.MinSecondsBetweenRecoveries + 1);
        Assert.InRange(notices, 2, 3); // t=0.1 s, ~60 s, ~120 s at most
    }

    [Fact]
    public void Logging_StaysBounded_WhenEveryTickFails()
    {
        var p = new TickFailurePolicy();
        int logs = 0, suppressedSum = 0;
        for (int i = 0; i < 60000; i++)
        {
            var a = p.OnFailure("boom", i * 0.001);
            if (a.Log) { logs++; suppressedSum += a.Suppressed; }
        }
        Assert.InRange(logs, 1, 60 / (int)TickFailurePolicy.SameMessageLogSeconds + 1);
        Assert.True(suppressedSum > 50000);
    }

    [Fact]
    public void RecoveredText_Bilingual()
    {
        Assert.Contains("恢复", TickFailurePolicy.RecoveredText(true));
        Assert.Contains("recovered", TickFailurePolicy.RecoveredText(false));
    }
}

public class NonGamepadReprobeTests
{
    [Fact]
    public void Schedule_SoonAtFirst_ThenEvery30s()
    {
        var r = new NonGamepadReprobe();
        Assert.Equal(1, r.OnNotGamepad());
        Assert.Equal(3, r.OnNotGamepad());
        Assert.Equal(10, r.OnNotGamepad());
        Assert.Equal(30, r.OnNotGamepad());
        for (int i = 0; i < 100; i++) Assert.Equal(NonGamepadReprobe.SteadySeconds, r.OnNotGamepad());
    }

    [Fact]
    public void NeverGivesUp_AndResetsWhenTheGamepadAppears()
    {
        var r = new NonGamepadReprobe();
        for (int i = 0; i < 10; i++) r.OnNotGamepad();
        r.OnGamepad();
        Assert.Equal(0, r.Misses);
        Assert.Equal(1, r.OnNotGamepad());
    }

    [Fact]
    public void LogsOnlyTheFirstMissAndTheSwitchToSteady()
    {
        var r = new NonGamepadReprobe();
        var logged = new List<int>();
        for (int i = 1; i <= 20; i++)
        {
            r.OnNotGamepad();
            if (r.ShouldLogMiss) logged.Add(i);
        }
        Assert.Equal(new[] { 1, NonGamepadReprobe.ScheduleSeconds.Length }, logged);
    }

    [Fact]
    public void GenuinelyNonGamepad_CostsAtMostAFewProbesPerMinute()
    {
        var r = new NonGamepadReprobe();
        double t = 0;
        int probes = 0;
        while (t < 600) { t += r.OnNotGamepad(); probes++; }
        Assert.InRange(probes, 20, 25); // ~10 minutes at one probe per 30 s
    }
}

public class HidLivenessTests
{
    static PadSnapshot Pad(double lastReport, bool linkAlive) => new()
    {
        Id = "hid", IsDualSense = true, Connected = true, LastReportAt = lastReport, LinkAlive = linkAlive,
        LeftX = 0.9, Cross = true, Options = true, Touch0 = new TouchContact { Active = true, X = 1, Y = 1 },
    };

    [Fact]
    public void RecentReport_IsFresh()
    {
        Assert.Equal(HidPadFreshness.Fresh, HidPadLiveness.Classify(Pad(100, false), 100 + PadSource.HidStaleSeconds - 1));
        Assert.Equal(HidPadFreshness.Fresh, HidPadLiveness.Classify(Pad(100, true), 101));
    }

    [Fact]
    public void IdleButConnected_IsNeverStale()
    {
        // A virtual pad that reports only on change, on the couch for an hour: still Jack's controller.
        var pad = Pad(100, linkAlive: true);
        Assert.Equal(HidPadFreshness.IdleConnected, HidPadLiveness.Classify(pad, 100 + 3600));
        Assert.False(PadSource.IsStale(pad, 100 + 3600));
    }

    [Fact]
    public void SilentWithoutLiveHandle_IsStale()
    {
        var pad = Pad(100, linkAlive: false);
        Assert.Equal(HidPadFreshness.Stale, HidPadLiveness.Classify(pad, 100 + PadSource.HidStaleSeconds + 1));
        Assert.True(PadSource.IsStale(pad, 100 + PadSource.HidStaleSeconds + 1));
    }

    [Fact]
    public void XInputSnapshots_AreAlwaysFresh()
    {
        Assert.Equal(HidPadFreshness.Fresh, HidPadLiveness.Classify(new PadSnapshot { Id = "xinput:0" }, 1e9));
    }

    [Fact]
    public void Neutralize_ReleasesEveryControl_KeepsIdentity()
    {
        var pad = Pad(1, true);
        pad.Name = "DualSense Edge";
        pad.IsDualSenseEdge = true;
        pad.Used = true;
        pad.RightTrigger = 1;
        pad.R2Digital = pad.LeftPaddle = pad.FnL = pad.Ps = pad.TouchpadClick = pad.DpadUp = true;
        HidPadLiveness.Neutralize(pad);
        Assert.False(pad.HasInput);
        Assert.Equal(0u, pad.ButtonMask);
        Assert.Equal(0, pad.LeftX);
        Assert.Equal(0, pad.RightTrigger);
        Assert.False(pad.Touching);
        Assert.Equal("hid", pad.Id);
        Assert.Equal("DualSense Edge", pad.Name);
        Assert.True(pad.Used);
        Assert.True(pad.Connected);
        Assert.True(pad.IsDualSenseEdge);
        Assert.True(pad.LinkAlive);
    }

    [Fact]
    public void Session_ReportsLinkAlive_WhileTheHandleIsOpen()
    {
        double now = 10;
        var link = new FakeLink();
        var session = new HidPadSession("p", () => link, () => now, _ => { });
        link.Reports.Enqueue(UsbReport());
        session.Step();
        var pads = new List<PadSnapshot>();
        session.Poll(pads, new List<HidTouchEvent>());
        Assert.Single(pads);
        Assert.True(pads[0].LinkAlive);
        // Silence (timeouts) for minutes: the handle is still open, the pad stays alive.
        now = 600;
        session.Step();
        pads.Clear();
        session.Poll(pads, new List<HidTouchEvent>());
        Assert.True(pads[0].LinkAlive);
        Assert.Equal(HidPadFreshness.IdleConnected, HidPadLiveness.Classify(pads[0], now));
        // The read fails (device gone): the pad is released at once.
        link.Fail = true;
        session.Step();
        pads.Clear();
        session.Poll(pads, new List<HidTouchEvent>());
        Assert.Empty(pads);
    }

    /// <summary>Neutral USB report (the first one logged on JackPC, touches lifted).</summary>
    static byte[] UsbReport()
    {
        var r = new byte[64];
        Convert.FromHexString("01808080800000010800000000000000").CopyTo(r, 0);
        r[33] = r[37] = 0x80;
        return r;
    }

    sealed class FakeLink : IHidLink
    {
        public readonly Queue<byte[]> Reports = new();
        public bool Fail;
        public string Name => "DualSense";
        public ushort ProductId => DualSenseReportParser.ProductDualSense;
        public int InputReportLength => 64;

        public HidReadResult Read(byte[] buffer, int timeoutMs, out int count, out int error)
        {
            count = 0;
            error = 0;
            if (Fail) { error = 1167; return HidReadResult.Failed; }
            if (Reports.Count == 0) return HidReadResult.Timeout;
            var r = Reports.Dequeue();
            r.CopyTo(buffer, 0);
            count = r.Length;
            return HidReadResult.Report;
        }

        public void Dispose() { }
    }
}

public class EdgeRelayDropDiagnosticsTests
{
    [Fact]
    public void EachReason_LogsAtMostOncePer60s_WithCounts()
    {
        var d = new EdgeRelayDropDiagnostics();
        var first = d.OnDrop(EdgeRelayDropReason.HmacMismatch, 0);
        Assert.True(first.Log);
        Assert.Contains("HMAC", first.Message);
        Assert.Contains("1 in the last 60 s", first.Message);
        for (int i = 1; i <= 9; i++) Assert.False(d.OnDrop(EdgeRelayDropReason.HmacMismatch, i).Log);
        var next = d.OnDrop(EdgeRelayDropReason.HmacMismatch, 60);
        Assert.True(next.Log);
        Assert.Contains("10 in the last 60 s", next.Message);
        Assert.False(first.ShowNotice || next.ShowNotice); // HMAC never raises the clock notice
    }

    [Fact]
    public void Reasons_AreRateLimitedIndependently()
    {
        var d = new EdgeRelayDropDiagnostics();
        Assert.True(d.OnDrop(EdgeRelayDropReason.HmacMismatch, 0).Log);
        Assert.True(d.OnDrop(EdgeRelayDropReason.ClockSkew, 0.1, 45).Log);
        Assert.True(d.OnDrop(EdgeRelayDropReason.Malformed, 0.2).Log);
        Assert.False(d.OnDrop(EdgeRelayDropReason.ClockSkew, 0.3, 45).Log);
    }

    [Fact]
    public void Skew_LogIncludesTheObservedSkewAndDirection()
    {
        var d = new EdgeRelayDropDiagnostics();
        var a = d.OnDrop(EdgeRelayDropReason.ClockSkew, 0, -42.5);
        Assert.True(a.Log);
        Assert.Contains("-42.5", a.Message);
        Assert.Contains("behind", a.Message);
        var b = new EdgeRelayDropDiagnostics().OnDrop(EdgeRelayDropReason.ClockSkew, 0, 31);
        Assert.Contains("ahead", b.Message);
    }

    [Fact]
    public void PersistentSkew_RaisesOneNotice_ThenAtMostEvery10Minutes()
    {
        var d = new EdgeRelayDropDiagnostics();
        int notices = 0;
        double firstNoticeAt = -1;
        // A packet every 2 s for 30 minutes, all rejected for skew.
        for (double t = 0; t < 1800; t += 2)
        {
            if (d.OnDrop(EdgeRelayDropReason.ClockSkew, t, 95).ShowNotice)
            {
                notices++;
                if (firstNoticeAt < 0) firstNoticeAt = t;
            }
        }
        Assert.InRange(firstNoticeAt, EdgeRelayDropDiagnostics.PersistentSkewSeconds, EdgeRelayDropDiagnostics.PersistentSkewSeconds + 2);
        Assert.Equal(3, notices); // ~10 s, ~610 s, ~1210 s
    }

    [Fact]
    public void TransientSkew_FollowedByAcceptedPackets_RaisesNoNotice()
    {
        var d = new EdgeRelayDropDiagnostics();
        for (double t = 0; t < 600; t += 5)
        {
            Assert.False(d.OnDrop(EdgeRelayDropReason.ClockSkew, t, 40).ShowNotice);
            d.OnAccepted(); // the next packet got through: not a persistent skew
        }
    }

    [Fact]
    public void ASingleOddPacket_IsNotPersistent()
    {
        var d = new EdgeRelayDropDiagnostics();
        Assert.False(d.OnDrop(EdgeRelayDropReason.ClockSkew, 0, 50).ShowNotice);
        Assert.False(d.OnDrop(EdgeRelayDropReason.ClockSkew, 30, 50).ShowNotice); // only 2 packets
    }

    [Fact]
    public void IsThreadSafe()
    {
        var d = new EdgeRelayDropDiagnostics();
        int logs = 0;
        Parallel.For(0, 2000, i => { if (d.OnDrop((EdgeRelayDropReason)(i % 7), 1, 40).Log) Interlocked.Increment(ref logs); });
        Assert.Equal(7, logs);
    }

    [Fact]
    public void SkewNotice_Bilingual_RoundsTheSkew()
    {
        Assert.Contains("95", EdgeRelayDropDiagnostics.SkewNotice(-95.4, true));
        Assert.Contains("时钟", EdgeRelayDropDiagnostics.SkewNotice(40, true));
        Assert.Contains("clocks differ by 40 s", EdgeRelayDropDiagnostics.SkewNotice(40.2, false));
    }

    [Fact]
    public void ReplayWindow_IsStillThirtySeconds()
    {
        // The ±30 s window is shared with the Mac sender (edgerelay.swift); this PR only diagnoses it.
        var w = new EdgeRelayReplayWindow();
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("mac", 1000 - 29, 1, 1000));
        Assert.Equal(EdgeRelayReplayWindow.Result.TimestampTooOld, w.Check("mac", 1000 - 31, 2, 1000));
        Assert.Equal(EdgeRelayReplayWindow.Result.TimestampTooNew, w.Check("mac", 1000 + 31, 3, 1000));
    }
}

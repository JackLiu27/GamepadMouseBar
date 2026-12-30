namespace GamepadMouseBar.Core;

// HD haptics resilience policy (pure, unit-tested; mirrors macOS Sources/hapticshealth.swift).
//
// Audio haptics on the DualSense only play while the controller is in audio-haptics mode. Any
// host output report with valid_flag0 bit1 (UseRumbleNotHaptics) switches it to rumble emulation
// and channels 3/4 are then silently ignored: the audio stream keeps running and nothing errors.
// Games, stream clients, Steam Input and the OS can send such reports at any time, so the enable
// report (DualSenseHapticsReport.EnableAudioHapticsUsb) is re-asserted, not sent once: on
// state-change events right away, otherwise at most once per RefreshInterval before a pulse.

/// <summary>Why the DualSense audio-haptics mode report is (re)sent.</summary>
public enum HapticsAssertReason
{
    Initial,            // first pulse on this pad
    OutputReopened,     // the audio output was (re)opened
    DictationStarted,   // voice typing started (mic opened)
    DictationEnded,     // voice typing ended
    PassthroughEnded,   // a game / stream client owned the controller
    Recovery,           // explicit recovery request / controller reconnect
    IdleGap,            // first pulse after an idle gap
    Refresh,            // periodic re-assert while pulses keep coming
    Notice,             // unconfirmed hint
}

public static class HapticsAssertReasons
{
    /// <summary>State-change events bypass the refresh throttle (only EventFloor applies).</summary>
    public static bool IsEvent(this HapticsAssertReason r) => r is HapticsAssertReason.OutputReopened
        or HapticsAssertReason.DictationStarted or HapticsAssertReason.DictationEnded
        or HapticsAssertReason.PassthroughEnded or HapticsAssertReason.Recovery;

    /// <summary>Same spelling as the macOS rawValue, for identical logs.</summary>
    public static string Name(this HapticsAssertReason r)
    {
        var s = r.ToString();
        return char.ToLowerInvariant(s[0]) + s[1..];
    }
}

/// <summary>Decides when to (re)send the audio-haptics enable report for one pad. Times in seconds.</summary>
public sealed class HapticsModeKeeper
{
    /// <summary>Non-event re-asserts at most once per second: rapid clicks never spam HID reports.</summary>
    public const double RefreshInterval = 1.0;
    /// <summary>A pulse after this much silence counts as an idle gap.</summary>
    public const double IdleGap = 3.0;
    /// <summary>Never two reports within 100 ms, even for events.</summary>
    public const double EventFloor = 0.1;

    public double? LastAssertAt { get; private set; }
    public double? LastAttemptAt { get; private set; }
    public double? LastPulseAt { get; private set; }
    public HapticsAssertReason? PendingEvent { get; private set; }
    public bool PendingNotice { get; private set; }
    public bool HasAsserted => LastAssertAt != null;

    public void Note(HapticsAssertReason reason)
    {
        if (reason.IsEvent()) PendingEvent = reason;
        else if (reason == HapticsAssertReason.Notice) PendingNotice = true;
    }

    /// <summary>Pure decision. forPulse: an HD pulse is about to play (else a standalone re-assert).</summary>
    public HapticsAssertReason? Decide(double now, bool forPulse)
    {
        if (LastAttemptAt is double attempt)
        {
            double since = now - attempt;
            if (since < EventFloor) return null;
            // A failed write is retried at most once per RefreshInterval.
            if (LastAssertAt != attempt && since < RefreshInterval) return null;
        }
        if (LastAssertAt is not double asserted) return forPulse ? HapticsAssertReason.Initial : null;
        if (PendingEvent is HapticsAssertReason e) return e;
        if (now - asserted < RefreshInterval) return null;
        if (forPulse)
            return LastPulseAt is double p && now - p < IdleGap ? HapticsAssertReason.Refresh : HapticsAssertReason.IdleGap;
        return PendingNotice ? HapticsAssertReason.Notice : null;
    }

    /// <summary>Call right before an HD pulse; send the report when non-null, then call Asserted.</summary>
    public HapticsAssertReason? BeforePulse(double now)
    {
        var r = Decide(now, forPulse: true);
        LastPulseAt = now;
        return r;
    }

    /// <summary>Standalone re-assert (delayed after voice typing / passthrough end). Never the first report.</summary>
    public HapticsAssertReason? Standalone(double now) => Decide(now, forPulse: false);

    public void Asserted(double now, bool ok)
    {
        LastAttemptAt = now;
        if (!ok) return;
        LastAssertAt = now;
        PendingEvent = null;
        PendingNotice = false;
    }
}

/// <summary>Exponential retry backoff for an output that failed to open / recover. A failure never
/// disables HD haptics for good while the endpoint is still present.</summary>
public sealed class HapticsRetryBackoff
{
    public const double BaseDelay = 1.0;
    public const double MaxDelay = 30.0;

    public int Failures { get; private set; }
    public double RetryAt { get; private set; }

    public bool CanAttempt(double now) => Failures == 0 || now >= RetryAt;

    public double Failed(double now)
    {
        Failures++;
        double delay = Math.Min(MaxDelay, BaseDelay * Math.Pow(2, Failures - 1));
        RetryAt = now + delay;
        return delay;
    }

    public void Succeeded()
    {
        Failures = 0;
        RetryAt = 0;
    }
}

/// <summary>At most one event per Interval; counts what it suppressed (concise, rate-limited logs).</summary>
public sealed class HapticsRateGate
{
    public double Interval { get; }
    public double? Last { get; private set; }
    public int Suppressed { get; private set; }

    public HapticsRateGate(double interval) { Interval = interval; }

    public bool Allow(double now, out int suppressedSinceLast)
    {
        suppressedSinceLast = 0;
        if (Last is double last && now - last < Interval)
        {
            Suppressed++;
            return false;
        }
        Last = now;
        suppressedSinceLast = Suppressed;
        Suppressed = 0;
        return true;
    }
}

public enum HapticsOutputFault
{
    DeviceGone,     // endpoint no longer active / present
    FormatChanged,  // channel count no longer matches the open stream
    StartFailed,    // IAudioClient::Start failed
    NotRunning,     // we think it runs, the stream says it does not
    Stalled,        // running, but the buffer has not drained
    Invalidated,    // AUDCLNT_E_DEVICE_INVALIDATED or another stream error
}

/// <summary>Snapshot of an audio output, taken when a pulse is queued or shortly after.</summary>
public sealed record HapticsOutputProbe(
    bool DeviceAlive = true,
    bool ChannelsMatch = true,
    bool StartOk = true,
    bool ClaimedRunning = true,
    bool? ReportedRunning = null,
    ulong ProgressAtQueue = 0,   // render callbacks (macOS) / frames consumed (Windows) at queue time
    ulong ProgressNow = 0,
    double Elapsed = 0);         // seconds since the pulse was queued

/// <summary>Output watchdog: what is wrong with an output (null when healthy), and the level rule.</summary>
public static class HapticsOutputHealth
{
    /// <summary>A running output that has not progressed for this long after a pulse is stalled.</summary>
    public const double StallWindow = 0.35;
    /// <summary>Volume set when the controller's own endpoint was found muted / at zero.</summary>
    public const double RestoreVolume = 0.5;
    /// <summary>Mute / volume are re-checked at most this often.</summary>
    public const double LevelCheckInterval = 5.0;
    /// <summary>Auto-recoveries (reopen) at most this often; logs share the gate.</summary>
    public const double RecoveryInterval = 2.0;

    public static HapticsOutputFault? Fault(HapticsOutputProbe p)
    {
        if (!p.DeviceAlive) return HapticsOutputFault.DeviceGone;
        if (!p.ChannelsMatch) return HapticsOutputFault.FormatChanged;
        if (!p.StartOk) return HapticsOutputFault.StartFailed;
        if (!p.ClaimedRunning) return null;
        if (p.ReportedRunning == false) return HapticsOutputFault.NotRunning;
        if (p.Elapsed >= StallWindow && p.ProgressNow == p.ProgressAtQueue) return HapticsOutputFault.Stalled;
        return null;
    }

    /// <summary>Muted, or volume (0..1 scalar) effectively zero. Null means "no such control".</summary>
    public static bool LevelNeedsRestore(bool? muted, double? volume) =>
        muted == true || (volume is double v && v <= 0.001);
}

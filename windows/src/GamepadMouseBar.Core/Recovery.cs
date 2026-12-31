namespace GamepadMouseBar.Core;

// Self-healing policies (audit P0-7 / P0-11): no path may fail once and then stay dead for the rest
// of the session. All pure and clock-injected, so they are unit tested; the app holds the I/O.

/// <summary>Bounded retry schedule: 1 s, 2 s, 5 s, then every 10 s.</summary>
public static class BindRetrySchedule
{
    public static readonly double[] ScheduleSeconds = { 1, 2, 5, 10 };

    /// <param name="attempt">0 for the first retry after the first failure.</param>
    public static double DelaySeconds(int attempt) =>
        ScheduleSeconds[Math.Clamp(attempt, 0, ScheduleSeconds.Length - 1)];

    public static int DelayMs(int attempt) => (int)(DelaySeconds(attempt) * 1000);
}

/// <summary>
/// "At most once per interval" with a count of what was swallowed in between. Not thread-safe by
/// itself unless <see cref="Synchronized"/> is used (it then locks internally).
/// </summary>
public sealed class RateLimiter
{
    readonly double _intervalSeconds;
    readonly object? _gate;
    double _last = double.NegativeInfinity;
    int _suppressed;

    public RateLimiter(double intervalSeconds, bool synchronized = false)
    {
        _intervalSeconds = intervalSeconds;
        _gate = synchronized ? new object() : null;
    }

    public static RateLimiter Synchronized(double intervalSeconds) => new(intervalSeconds, true);

    /// <summary>True when the event may be reported now; <paramref name="suppressed"/> is how many
    /// were swallowed since the last reported one.</summary>
    public bool TryAcquire(double now, out int suppressed)
    {
        if (_gate == null) return TryCore(now, out suppressed);
        lock (_gate) return TryCore(now, out suppressed);
    }

    public bool TryAcquire(double now) => TryAcquire(now, out _);

    bool TryCore(double now, out int suppressed)
    {
        // A clock that went backwards (resume, time sync) must not silence the limiter for good.
        if (now - _last >= _intervalSeconds || now < _last)
        {
            suppressed = _suppressed;
            _suppressed = 0;
            _last = now;
            return true;
        }
        _suppressed++;
        suppressed = 0;
        return false;
    }

    public void Reset()
    {
        if (_gate == null) { _last = double.NegativeInfinity; _suppressed = 0; return; }
        lock (_gate) { _last = double.NegativeInfinity; _suppressed = 0; }
    }
}

/// <summary>What the cursor loop should do after a tick threw.</summary>
/// <param name="Log">Write this failure to the log (rate limited).</param>
/// <param name="Suppressed">Failures not logged since the previous logged one.</param>
/// <param name="Recover">Reset the engine's transient state now (release buttons, gestures, motion).</param>
/// <param name="Notify">Also show the "recovered" toast (rarer than <paramref name="Recover"/>).</param>
public readonly record struct TickFailureAction(bool Log, int Suppressed, bool Recover, bool Notify, int Consecutive);

/// <summary>
/// The 1000 Hz cursor loop must never wedge silently: one failing tick is logged, a persistent
/// failure (~100 consecutive ticks or ~1 s) resets the transient sub-state and tells the user,
/// and the loop keeps running. A successful tick clears the streak. Cursor thread only.
/// </summary>
public sealed class TickFailurePolicy
{
    public const int RecoverAfterConsecutive = 100;
    public const double RecoverAfterSeconds = 1.0;
    /// <summary>A failure that never goes away must not reset the engine 10 times a second.</summary>
    public const double MinSecondsBetweenRecoveries = 5.0;
    public const double MinSecondsBetweenNotices = 60.0;
    /// <summary>The same message is logged at most this often; a new message is logged at once.</summary>
    public const double SameMessageLogSeconds = 5.0;

    int _consecutive;
    double _streakStart;
    double _lastRecovery = double.NegativeInfinity;
    double _lastNotice = double.NegativeInfinity;
    double _lastLog = double.NegativeInfinity;
    string? _lastMessage;
    int _suppressed;

    public int Consecutive => _consecutive;
    public long TotalRecoveries { get; private set; }

    public void OnSuccess() => _consecutive = 0;

    public TickFailureAction OnFailure(string message, double now)
    {
        if (_consecutive == 0) _streakStart = now;
        _consecutive++;

        bool log = message != _lastMessage || now - _lastLog >= SameMessageLogSeconds || now < _lastLog;
        int swallowed = 0;
        if (log)
        {
            swallowed = _suppressed;
            _suppressed = 0;
            _lastLog = now;
            _lastMessage = message;
        }
        else _suppressed++;

        bool persistent = _consecutive >= RecoverAfterConsecutive
            || (_consecutive >= 2 && now - _streakStart >= RecoverAfterSeconds);
        bool recover = persistent && (now - _lastRecovery >= MinSecondsBetweenRecoveries || now < _lastRecovery);
        bool notify = false;
        if (recover)
        {
            _lastRecovery = now;
            TotalRecoveries++;
            notify = now - _lastNotice >= MinSecondsBetweenNotices || now < _lastNotice;
            if (notify) _lastNotice = now;
            // Start a fresh streak: if the reset did not help, the next recovery waits its turn.
            _consecutive = 0;
        }
        return new TickFailureAction(log, swallowed, recover, notify, _consecutive);
    }

    public static string RecoveredText(bool zh) =>
        zh ? "GamepadMouseBar 遇到错误，已自动恢复" : "GamepadMouseBar hit an error and recovered";
}

/// <summary>
/// HID paths whose collection did not look like a gamepad. A streamed virtual DualSense (Vibepollo /
/// usbip) can briefly expose odd caps while it initializes, so "not a gamepad" is re-checked: soon at
/// first, then every 30 s. Genuinely non-gamepad collections cost one CreateFile + caps read per 30 s.
/// </summary>
public sealed class NonGamepadReprobe
{
    public static readonly double[] ScheduleSeconds = { 1, 3, 10, 30 };
    public const double SteadySeconds = 30;

    int _misses;

    /// <summary>Consecutive "not a gamepad" results.</summary>
    public int Misses => _misses;

    /// <summary>Records a "not a gamepad" result; returns how long to wait before probing again.</summary>
    public double OnNotGamepad()
    {
        double d = ScheduleSeconds[Math.Min(_misses, ScheduleSeconds.Length - 1)];
        _misses++;
        return d;
    }

    /// <summary>The path opened as a gamepad (or failed in a way that is retried anyway).</summary>
    public void OnGamepad() => _misses = 0;

    /// <summary>Log only the first miss of a run and the switch to the steady interval.</summary>
    public bool ShouldLogMiss => _misses == 1 || _misses == ScheduleSeconds.Length;
}

public enum HidPadFreshness
{
    /// <summary>Reported recently.</summary>
    Fresh,
    /// <summary>Silent for a long time but the handle is open with a read pending and the path still
    /// enumerates: an idle couch controller that only reports on change. Keeps its seat; its frozen
    /// input is neutralized so a stuck stick / button can never drive the PC forever.</summary>
    IdleConnected,
    /// <summary>Silent and no live handle: drop it.</summary>
    Stale,
}

public static class HidPadLiveness
{
    public static HidPadFreshness Classify(PadSnapshot pad, double now)
    {
        if (pad.LastReportAt <= 0 || now - pad.LastReportAt <= PadSource.HidStaleSeconds) return HidPadFreshness.Fresh;
        return pad.LinkAlive ? HidPadFreshness.IdleConnected : HidPadFreshness.Stale;
    }

    /// <summary>Releases every control of a frozen snapshot (identity, seat and flags are kept).</summary>
    public static void Neutralize(PadSnapshot p)
    {
        p.LeftX = p.LeftY = p.RightX = p.RightY = 0;
        p.LeftTrigger = p.RightTrigger = 0;
        p.DpadUp = p.DpadDown = p.DpadLeft = p.DpadRight = false;
        p.Cross = p.Circle = p.Square = p.Triangle = false;
        p.L1 = p.R1 = p.L2Digital = p.R2Digital = false;
        p.Create = p.Options = p.L3 = p.R3 = false;
        p.Ps = p.TouchpadClick = p.Mute = false;
        p.FnL = p.FnR = p.LeftPaddle = p.RightPaddle = false;
        p.Touch0 = default;
        p.Touch1 = default;
    }
}

/// <summary>Why the Edge Relay receiver dropped a datagram.</summary>
public enum EdgeRelayDropReason { NonPrivateSource, Malformed, HmacMismatch, Undecodable, ClockSkew, Replay, Oversize }

/// <param name="Log">Write <paramref name="Message"/> now.</param>
/// <param name="ShowNotice">Show the (non-blocking) clock-skew notice now.</param>
public readonly record struct EdgeRelayDiagnostic(bool Log, string Message, bool ShowNotice, double SkewSeconds);

/// <summary>
/// Drop diagnostics for the Edge Relay receiver. Each reason logs at most once per 60 s, with the
/// count since the previous line (and, for clock skew, the last and largest observed skew). A skew
/// that persists — every packet for ≥ 10 s rejected, nothing accepted — raises a brief notice at
/// most every 10 minutes: the Mac and the PC clocks must agree within ±30 s
/// (<see cref="EdgeRelayReplayWindow"/>). Thread-safe (receive thread + timers).
/// </summary>
public sealed class EdgeRelayDropDiagnostics
{
    public const double LogIntervalSeconds = 60;
    public const double NoticeIntervalSeconds = 600;
    public const double PersistentSkewSeconds = 10;
    public const int PersistentSkewPackets = 3;

    readonly object _gate = new();
    readonly Dictionary<EdgeRelayDropReason, (double LastLog, int Count)> _byReason = new();
    double _skewStreakStart = double.NaN;
    int _skewStreakPackets;
    double _maxAbsSkew;
    double _lastNotice = double.NegativeInfinity;

    /// <param name="skewSeconds">For <see cref="EdgeRelayDropReason.ClockSkew"/>: sender timestamp − our clock
    /// (positive: the sender's clock is ahead).</param>
    public EdgeRelayDiagnostic OnDrop(EdgeRelayDropReason reason, double now, double skewSeconds = 0, string? detail = null)
    {
        lock (_gate)
        {
            var (lastLog, count) = _byReason.TryGetValue(reason, out var e) ? e : (double.NegativeInfinity, 0);
            count++;
            bool notice = false;
            if (reason == EdgeRelayDropReason.ClockSkew)
            {
                if (double.IsNaN(_skewStreakStart)) { _skewStreakStart = now; _skewStreakPackets = 0; _maxAbsSkew = 0; }
                _skewStreakPackets++;
                _maxAbsSkew = Math.Max(_maxAbsSkew, Math.Abs(skewSeconds));
                if (_skewStreakPackets >= PersistentSkewPackets && now - _skewStreakStart >= PersistentSkewSeconds
                    && (now - _lastNotice >= NoticeIntervalSeconds || now < _lastNotice))
                {
                    notice = true;
                    _lastNotice = now;
                }
            }
            bool log = now - lastLog >= LogIntervalSeconds || now < lastLog;
            string message = "";
            if (log)
            {
                message = Describe(reason, count, skewSeconds, detail);
                _byReason[reason] = (now, 0);
            }
            else _byReason[reason] = (lastLog, count);
            return new EdgeRelayDiagnostic(log, message, notice, skewSeconds);
        }
    }

    /// <summary>A packet passed every check: the skew streak is over.</summary>
    public void OnAccepted()
    {
        lock (_gate)
        {
            _skewStreakStart = double.NaN;
            _skewStreakPackets = 0;
            _maxAbsSkew = 0;
        }
    }

    string Describe(EdgeRelayDropReason reason, int count, double skew, string? detail)
    {
        string what = reason switch
        {
            EdgeRelayDropReason.NonPrivateSource => "rejected non-private source",
            EdgeRelayDropReason.Malformed => "malformed packet (no HMAC separator)",
            EdgeRelayDropReason.HmacMismatch => "HMAC verification failed (secret mismatch?)",
            EdgeRelayDropReason.Undecodable => "failed to decode packet JSON",
            EdgeRelayDropReason.ClockSkew => "timestamp outside ±30 s (clock skew)",
            EdgeRelayDropReason.Replay => "replayed sequence",
            _ => "oversize packet",
        };
        string s = "dropped: " + what + ", " + count + " in the last " + LogIntervalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " s";
        if (reason == EdgeRelayDropReason.ClockSkew)
            s += ", skew " + skew.ToString("+0.0;-0.0", System.Globalization.CultureInfo.InvariantCulture) + " s (max |" +
                 _maxAbsSkew.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "| s; sender " + (skew > 0 ? "ahead" : "behind") + ")";
        if (!string.IsNullOrEmpty(detail)) s += " — " + detail;
        return s;
    }

    public static string SkewNotice(double skewSeconds, bool zh)
    {
        string n = Math.Abs(skewSeconds).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        return zh ? "Edge Relay：Mac 与 PC 时钟相差 " + n + " 秒，请同步系统时间"
                  : "Edge Relay: Mac and PC clocks differ by " + n + " s; sync the system time";
    }
}

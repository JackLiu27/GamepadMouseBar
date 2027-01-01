namespace GamepadMouseBar.Core;

// Edge Relay v2 (protocol/edge-relay.json is the single source of truth; the unit tests load it and
// fail if anything here drifts). Pure and clock-injected: the app (EdgeRelayReceiver, Engine) does
// the I/O.
//   - pc_status: the PC answers every verified ping with its health (controllers, mouse_mode,
//     service_state, version, hid_err, ping_seq) on the same socket, to the datagram's source.
//   - type_text_ack: every type_text copy is acked (msg_id, status).
//   - Emergency remote mouse: remote_mode / remote_move / remote_click / remote_scroll /
//     remote_key, injected through InputInjector (so the SYSTEM service covers the UAC secure
//     desktop) ONLY while the sender has an enabled remote_mode session AND the PC has 0 usable
//     controllers. Rate limited per type, allowlisted keys, clamped deltas, buttons released on
//     timeout / exit / a controller coming back.

public static class EdgeRelaySpec
{
    public const int WireVersion = 1;
    public const int ProtocolLevel = 3;
    public const int Port = EdgeRelayConfig.DefaultPort;
    public const double TimestampWindowSeconds = EdgeRelayReplayWindow.DefaultMaxAgeSeconds;
    public const int ReplayWindowEntries = EdgeRelayReplayWindow.Capacity;
    /// <summary>The receiver dispatches voice_up itself if a voice_down is never followed by one.</summary>
    public const double PcVoiceDownSafetySeconds = 60.0;
    /// <summary>While listening the Mac re-sends voice_status listening (same session) whenever it sent
    /// nothing for this long, renewing the HUD pill (<see cref="VoiceRelayHud.ListeningSafetyMs"/>).</summary>
    public const double VoiceKeepaliveIntervalSeconds = 5.0;
    /// <summary>Mac forgotten-mic safety cap of one dictation session (no silence auto-stop).</summary>
    public const double VoiceMaxDurationSeconds = 600.0;
    public const int MsgIdDedupCapacity = EdgeRelayMsgIdDedup.Capacity;
    public const int MaxPacketBytes = 8192;
    public const int MaxTextBytesAccepted = 4 * EdgeRelayCodec.MaxTextBytes;

    public const double PingIntervalSeconds = 2.0;
    public const double NoResponseAfterSeconds = 6.0;
    public const double ControllersZeroAlertAfterSeconds = 3.0;

    public const double RemoteKeepaliveSeconds = 0.5;
    public const double RemoteButtonReleaseTimeoutSeconds = 2.0;
    public const double RemoteSessionTimeoutSeconds = 10.0;
    public const int MaxMoveDelta = 500;
    public const int MaxScrollDelta = 1200;

    /// <summary>Per packet type, packets per second (token bucket, burst = one second's worth / 4, at least 5).</summary>
    public static readonly IReadOnlyDictionary<EdgeRelayPacketType, double> RemoteRatePerSecond = new Dictionary<EdgeRelayPacketType, double>
    {
        [EdgeRelayPacketType.RemoteMode] = 20,
        [EdgeRelayPacketType.RemoteMove] = 250,
        [EdgeRelayPacketType.RemoteScroll] = 250,
        [EdgeRelayPacketType.RemoteClick] = 50,
        [EdgeRelayPacketType.RemoteKey] = 10,
    };

    public static bool IsRemoteInput(EdgeRelayPacketType t) =>
        t is EdgeRelayPacketType.RemoteMove or EdgeRelayPacketType.RemoteClick or EdgeRelayPacketType.RemoteScroll or EdgeRelayPacketType.RemoteKey;
}

/// <summary>The ONLY keys an emergency remote_key may press (lowercase, exact match).</summary>
public static class EdgeRelayRemoteKeys
{
    public const ushort VkTab = 0x09, VkReturn = 0x0D, VkMenu = 0x12, VkEscape = 0x1B, VkLWin = 0x5B;

    public static readonly IReadOnlyList<string> Allowed = new[] { "escape", "enter", "tab", "win", "alt_tab" };

    /// <summary>Virtual-key chord for an allowlisted key (pressed in order, released in reverse), else null.</summary>
    public static ushort[]? Chord(string? key) => key switch
    {
        "escape" => new[] { VkEscape },
        "enter" => new[] { VkReturn },
        "tab" => new[] { VkTab },
        "win" => new[] { VkLWin },
        "alt_tab" => new[] { VkMenu, VkTab },
        _ => null,
    };

    public static bool IsAllowed(string? key) => Chord(key) != null;
}

public enum RemoteButton { Left, Right, Middle }

public static class RemoteButtons
{
    public static RemoteButton? Parse(string? s) => s switch
    {
        "left" => RemoteButton.Left,
        "right" => RemoteButton.Right,
        "middle" => RemoteButton.Middle,
        _ => null,
    };

    public static string Wire(RemoteButton b) => b switch
    {
        RemoteButton.Left => "left",
        RemoteButton.Right => "right",
        _ => "middle",
    };
}

/// <summary>Token bucket per packet type. Not thread-safe (the receive thread owns it).</summary>
public sealed class EdgeRelayRateLimiter
{
    readonly Dictionary<EdgeRelayPacketType, (double Tokens, double Last)> _buckets = new();

    public bool TryAcquire(EdgeRelayPacketType type, double now)
    {
        if (!EdgeRelaySpec.RemoteRatePerSecond.TryGetValue(type, out double rate)) return true;
        double burst = Math.Max(5, rate / 4);
        var (tokens, last) = _buckets.TryGetValue(type, out var b) ? b : (burst, now);
        // A clock that went backwards refills nothing and never locks the bucket.
        double elapsed = Math.Max(0, now - last);
        tokens = Math.Min(burst, tokens + elapsed * rate);
        if (tokens < 1)
        {
            _buckets[type] = (tokens, now);
            return false;
        }
        _buckets[type] = (tokens - 1, now);
        return true;
    }

    public void Reset() => _buckets.Clear();
}

public enum RemoteVerdict
{
    Accept,
    /// <summary>The PC has a controller: emergency input is never injected then.</summary>
    RejectControllerPresent,
    /// <summary>No enabled remote_mode session from this sender (or it timed out).</summary>
    RejectNotEnabled,
    RejectRateLimited,
    RejectKeyNotAllowed,
    RejectBadButton,
}

/// <summary>What the engine must inject / release for one remote packet or tick.</summary>
public sealed class RemoteActions
{
    public int MoveDx, MoveDy, WheelDx, WheelDy;
    public readonly List<(RemoteButton Button, bool Down)> Buttons = new();
    public ushort[]? KeyChord;
    public string? Log;
    /// <summary>A session started / ended with this step (the PC shows a brief notice).</summary>
    public bool Started, Ended;
    /// <summary>remote_mode enabled was refused because the PC has a controller.</summary>
    public bool Refused;
    public bool IsEmpty => MoveDx == 0 && MoveDy == 0 && WheelDx == 0 && WheelDy == 0 && Buttons.Count == 0 && KeyChord == null;
}

/// <summary>
/// The emergency remote mouse acceptance gate and its button bookkeeping. Owned by one thread (the
/// engine's cursor thread: packets are posted there); clock injected (seconds, monotonic).
/// Rules (protocol/edge-relay.json "remote.acceptance_rule"):
///   - a remote_mode enabled=true starts / refreshes a session for that sender; enabled=false or no
///     remote packet for <see cref="EdgeRelaySpec.RemoteSessionTimeoutSeconds"/> ends it;
///   - remote input is accepted only with a live session from the same sender AND 0 controllers;
///   - every injected button that is still down is released when the session ends, after
///     <see cref="EdgeRelaySpec.RemoteButtonReleaseTimeoutSeconds"/> without any remote packet, or the
///     moment a controller is present;
///   - deltas are clamped; keys are allowlisted; rate limiting happens before (receiver).
/// </summary>
public sealed class EmergencyInputGate
{
    string? _sender;
    double _lastPacketAt = double.NegativeInfinity;
    readonly HashSet<RemoteButton> _down = new();

    public bool SessionActive(double now) => _sender != null && now - _lastPacketAt <= EdgeRelaySpec.RemoteSessionTimeoutSeconds;
    public string? Sender => _sender;
    public IReadOnlyCollection<RemoteButton> ButtonsDown => _down;

    /// <summary>remote_mode. Returns what to release when the session ends.</summary>
    public RemoteActions OnMode(string? sender, bool enabled, int controllers, double now)
    {
        var a = new RemoteActions();
        string who = sender ?? "";
        if (enabled)
        {
            if (controllers > 0)
            {
                ReleaseAll(a);
                if (_sender != null) { a.Log = "emergency remote mouse: OFF, the PC has " + controllers + " controller(s)"; a.Ended = true; }
                else a.Refused = true;   // logged rate limited by the caller (keepalives repeat it)
                _sender = null;
                return a;
            }
            if (_sender != who || !SessionActive(now))
            {
                ReleaseAll(a);   // another Mac / a new Mac session takes over cleanly
                a.Log = "emergency remote mouse: ON for " + (who.Length > 0 ? who : "unknown");
                a.Started = _sender == null || !SessionActive(now);
            }
            _sender = who;
            _lastPacketAt = now;
            return a;
        }
        if (_sender == who)
        {
            ReleaseAll(a);
            _sender = null;
            a.Log = "emergency remote mouse: OFF (Mac)";
            a.Ended = true;
        }
        return a;
    }

    /// <summary>remote_move / remote_click / remote_scroll / remote_key (already rate limited).</summary>
    public RemoteVerdict OnInput(EdgeRelayPacket p, int controllers, double now, RemoteActions a)
    {
        if (controllers > 0)
        {
            if (_sender != null) { a.Ended = true; a.Log = "emergency remote mouse: OFF (the PC has a controller again)"; }
            ReleaseAll(a);
            _sender = null;
            return RemoteVerdict.RejectControllerPresent;
        }
        if (!SessionActive(now) || _sender != (p.Sender ?? "")) return RemoteVerdict.RejectNotEnabled;
        switch (p.Type)
        {
            case EdgeRelayPacketType.RemoteMove:
                a.MoveDx = Clamp(p.Dx ?? 0, EdgeRelaySpec.MaxMoveDelta);
                a.MoveDy = Clamp(p.Dy ?? 0, EdgeRelaySpec.MaxMoveDelta);
                break;
            case EdgeRelayPacketType.RemoteScroll:
                a.WheelDx = Clamp(p.Dx ?? 0, EdgeRelaySpec.MaxScrollDelta);
                a.WheelDy = Clamp(p.Dy ?? 0, EdgeRelaySpec.MaxScrollDelta);
                break;
            case EdgeRelayPacketType.RemoteClick:
            {
                var b = RemoteButtons.Parse(p.Button);
                if (b == null || p.Down == null) return RemoteVerdict.RejectBadButton;
                bool down = p.Down.Value;
                // Idempotent: a repeated down / up (UDP reordering, retransmit) injects nothing twice.
                if (down && _down.Add(b.Value)) a.Buttons.Add((b.Value, true));
                else if (!down && _down.Remove(b.Value)) a.Buttons.Add((b.Value, false));
                break;
            }
            case EdgeRelayPacketType.RemoteKey:
            {
                var chord = EdgeRelayRemoteKeys.Chord(p.Key);
                if (chord == null) return RemoteVerdict.RejectKeyNotAllowed;
                a.KeyChord = chord;
                break;
            }
            default:
                return RemoteVerdict.RejectNotEnabled;
        }
        _lastPacketAt = now;
        return RemoteVerdict.Accept;
    }

    /// <summary>Every tick: releases held buttons after the packet timeout, ends a timed-out session,
    /// and drops everything the moment a controller is present.</summary>
    public RemoteActions Tick(int controllers, double now)
    {
        var a = new RemoteActions();
        if (_sender == null && _down.Count == 0) return a;
        if (controllers > 0)
        {
            ReleaseAll(a);
            if (_sender != null) { a.Log = "emergency remote mouse: OFF (the PC has a controller again)"; a.Ended = true; }
            _sender = null;
            return a;
        }
        if (_down.Count > 0 && now - _lastPacketAt > EdgeRelaySpec.RemoteButtonReleaseTimeoutSeconds)
        {
            ReleaseAll(a);
            a.Log = "emergency remote mouse: no packet for " + EdgeRelaySpec.RemoteButtonReleaseTimeoutSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " s, released held buttons";
        }
        if (_sender != null && !SessionActive(now))
        {
            ReleaseAll(a);
            _sender = null;
            a.Ended = true;
            a.Log = "emergency remote mouse: OFF (no packet for " + EdgeRelaySpec.RemoteSessionTimeoutSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " s)";
        }
        return a;
    }

    /// <summary>Engine reset / relay restart / dispose: release everything, end the session.</summary>
    public RemoteActions ReleaseAndEnd()
    {
        var a = new RemoteActions();
        ReleaseAll(a);
        _sender = null;
        return a;
    }

    void ReleaseAll(RemoteActions a)
    {
        foreach (var b in new[] { RemoteButton.Left, RemoteButton.Right, RemoteButton.Middle })
            if (_down.Remove(b)) a.Buttons.Add((b, false));
    }

    static int Clamp(int v, int max) => Math.Clamp(v, -max, max);
}

/// <summary>Health facts the PC reports in pc_status.</summary>
public readonly record struct PcHealth(int Controllers, bool MouseMode, InputServiceHealth Service, string Version, int LastHidError);

public static class EdgeRelayPcStatus
{
    public const string ServiceOk = "ok", ServiceDegraded = "degraded", ServiceNotInstalled = "not_installed";

    public static string ServiceState(InputServiceHealth h) => h switch
    {
        InputServiceHealth.NotInstalled => ServiceNotInstalled,
        InputServiceHealth.Synced or InputServiceHealth.Running => ServiceOk,
        _ => ServiceDegraded,
    };

    /// <summary>The reply to a ping. hid_err only while no controller is present (that is when it explains something).</summary>
    public static EdgeRelayPacket Build(PcHealth h, ulong pingSeq, bool remoteAccepted, string sender, ulong seq, double now) => new()
    {
        Version = 1,
        Type = EdgeRelayPacketType.PcStatus,
        Controllers = Math.Max(0, h.Controllers),
        MouseMode = h.MouseMode,
        ServiceState = ServiceState(h.Service),
        AppVersion = string.IsNullOrEmpty(h.Version) ? "unknown" : h.Version,
        HidError = h.Controllers == 0 && h.LastHidError != 0 ? h.LastHidError : null,
        PingSeq = pingSeq,
        Remote = remoteAccepted,
        Sender = sender,
        Sequence = seq,
        Timestamp = now,
    };

    public static EdgeRelayPacket Ack(string msgId, string status, string sender, ulong seq, double now) => new()
    {
        Version = 1,
        Type = EdgeRelayPacketType.TypeTextAck,
        MsgId = msgId,
        Status = status,
        Sender = sender,
        Sequence = seq,
        Timestamp = now,
    };
}

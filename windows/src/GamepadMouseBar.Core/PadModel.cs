namespace GamepadMouseBar.Core;

// Layered controller model (Windows port of Sources/padmodel.swift, same rules and test vectors):
//   Transport -> Identity & dedup -> Capabilities -> Normalized input + Seats -> Intents -> Outputs
// See docs/architecture.md. DS5Dongle and a plain wired DualSense are both "wired-class".

public enum PadTransport { DongleUsb, Usb, Bluetooth, StreamVirtual, XInput }

public enum PadFamily { DualSenseEdge, DualSense, Xbox, Other }

public static class PadTransportInfo
{
    public static bool IsWiredClass(this PadTransport t) => t is PadTransport.DongleUsb or PadTransport.Usb;

    /// <summary>Higher wins when one controller is visible on two transports at once.</summary>
    public static int Priority(this PadTransport t) => t switch
    {
        PadTransport.DongleUsb => 5,
        PadTransport.Usb => 4,
        PadTransport.Bluetooth => 3,
        PadTransport.StreamVirtual => 1,
        _ => 0
    };

    public static string Label(this PadTransport t, bool chinese) => t switch
    {
        PadTransport.DongleUsb or PadTransport.Usb => chinese ? "有线 / DS5Dongle" : "Wired / DS5Dongle",
        PadTransport.Bluetooth => chinese ? "蓝牙" : "Bluetooth",
        PadTransport.StreamVirtual => chinese ? "串流虚拟手柄" : "Stream (virtual)",
        _ => "XInput"
    };
}

public static class TransportClassifier
{
    /// <summary>🧪 Unconfirmed until the Pico 2 W arrives; extend after the first hardware log.</summary>
    public static readonly string[] DongleMarkers = { "ds5dongle", "ds5 dongle", "pico", "raspberry", "awalol" };
    public static readonly string[] VirtualMarkers = { "vibepollo", "sunshine", "vhf", "virtual", "root#", "swd#", "vigem" };

    /// <summary>Classifies a DualSense HID path. Confirmed = decided by a hard signal, else inferred.</summary>
    public static (PadTransport Transport, bool Confirmed) Classify(string devicePath, string product = "", string manufacturer = "", bool isXInput = false)
    {
        if (isXInput) return (PadTransport.XInput, true);
        string strings = (product + " " + manufacturer).ToLowerInvariant();
        string path = devicePath.ToLowerInvariant();
        if (VirtualMarkers.Any(m => strings.Contains(m) || path.Contains(m))) return (PadTransport.StreamVirtual, true);
        if (path.Contains("00001124-0000-1000-8000-00805f9b34fb") || path.Contains("bthenum")) return (PadTransport.Bluetooth, true);
        if (path.Contains("&mi_") || path.Contains("usb#"))
            return DongleMarkers.Any(strings.Contains) ? (PadTransport.DongleUsb, false) : (PadTransport.Usb, true);
        // Neither Bluetooth nor a USB composite function: in this setup, the streamed virtual pad.
        return path.Length > 0 ? (PadTransport.StreamVirtual, false) : (PadTransport.Usb, false);
    }
}

public static class PadIdentity
{
    public static string? NormalizeMac(string? raw)
    {
        if (raw == null) return null;
        var hex = new string(raw.ToLowerInvariant().Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 12 || hex == "000000000000" || hex == "ffffffffffff") return null;
        return hex;
    }

    /// <summary>DualSense feature report 0x09: bytes 1..6 are the MAC, least significant first.</summary>
    public static string? MacFromPairingReport(ReadOnlySpan<byte> report)
    {
        if (report.Length < 7 || report[0] != 0x09) return null;
        var sb = new System.Text.StringBuilder(12);
        for (int i = 6; i >= 1; i--) sb.Append(report[i].ToString("x2"));
        return NormalizeMac(sb.ToString());
    }

    /// <summary>MAC (same on Bluetooth and USB / DS5Dongle) &gt; serial &gt; model fallback.</summary>
    public static string StableKey(string? mac, string? serial, PadFamily family, string fallback)
    {
        if (NormalizeMac(mac) is string m) return "mac:" + m;
        if (NormalizeMac(serial) is string s) return "mac:" + s;
        if (!string.IsNullOrWhiteSpace(serial)) return "serial:" + serial.Trim().ToLowerInvariant();
        return "model:" + family + ":" + fallback;
    }

    public static bool HasHardIdentity(string key) => key.StartsWith("mac:") || key.StartsWith("serial:");
}

/// <summary>
/// One identity per physical controller across reconnects and transport switches. Fallback when
/// the MAC is unavailable: a pad without a hard identity inherits the key of the one controller of
/// the same family that left within <see cref="GraceSeconds"/>, if exactly one did and no other
/// unidentified pad of that family is connected.
/// </summary>
public sealed class IdentityResolver
{
    public const double GraceSeconds = 30;

    readonly record struct Departed(string Key, PadFamily Family, PadTransport Transport, double At);

    readonly Dictionary<string, (string Key, PadFamily Family, PadTransport Transport)> _live = new(StringComparer.Ordinal);
    readonly List<Departed> _departed = new();
    readonly List<string> _log = new();

    public string Resolve(string id, string? mac, string? serial, PadFamily family, PadTransport transport, string fallback, double now)
    {
        _departed.RemoveAll(d => now - d.At > GraceSeconds);
        string proposed = PadIdentity.StableKey(mac, serial, family, fallback);
        if (_live.TryGetValue(id, out var existing))
        {
            string key = existing.Key;
            if (PadIdentity.HasHardIdentity(proposed) && key != proposed)
            {
                _log.Add(id + ": identity refined " + key + " -> " + proposed);
                key = proposed;
            }
            _live[id] = (key, family, transport);
            return key;
        }
        string chosen = proposed;
        if (!PadIdentity.HasHardIdentity(proposed))
        {
            var candidates = _departed.Where(d => d.Family == family).ToList();
            bool otherUnidentified = _live.Any(kv => kv.Key != id && kv.Value.Family == family && !PadIdentity.HasHardIdentity(kv.Value.Key));
            if (candidates.Count == 1 && !otherUnidentified)
            {
                chosen = candidates[0].Key;
                _log.Add(id + ": no MAC, inherited " + chosen + " from the " + family + " that left " + candidates[0].Transport);
            }
        }
        foreach (var d in _departed.Where(d => d.Key == chosen && d.Transport != transport))
            _log.Add(id + ": " + chosen + " switched " + d.Transport + " -> " + transport);
        _departed.RemoveAll(d => d.Key == chosen);
        _live[id] = (chosen, family, transport);
        return chosen;
    }

    public void Depart(string id, double now)
    {
        if (!_live.Remove(id, out var e)) return;
        _departed.RemoveAll(d => d.Key == e.Key);
        _departed.Add(new Departed(e.Key, e.Family, e.Transport, now));
    }

    public IReadOnlyCollection<string> LiveIds => _live.Keys;

    public List<string> DrainLog()
    {
        var copy = _log.ToList();
        _log.Clear();
        return copy;
    }
}

public static class SourceDedup
{
    public readonly record struct Source(string Id, string Key, PadTransport Transport);

    /// <summary>
    /// Ids to use (best transport per physical controller), in the original order. Only hard
    /// identities (MAC / serial) are merged: a stale and a fresh Vibepollo virtual DualSense share
    /// only a model key and must both stay visible (merging them hid the live one: dead cursor).
    /// </summary>
    public static List<string> Active(IReadOnlyList<Source> sources)
    {
        var best = new Dictionary<string, Source>(StringComparer.Ordinal);
        foreach (var s in sources)
        {
            if (!PadIdentity.HasHardIdentity(s.Key)) continue;
            if (!best.TryGetValue(s.Key, out var b) || s.Transport.Priority() > b.Transport.Priority()) best[s.Key] = s;
        }
        var keep = best.Values.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
        return sources.Where(s => !PadIdentity.HasHardIdentity(s.Key) || keep.Contains(s.Id)).Select(s => s.Id).ToList();
    }
}

public enum CapabilityReason { None, NeedsWired, NotEdge, EdgeNotForwarded, NotDualSense, StreamUntested, StreamDependsOnHost, NoAudioDevice, NotReported, NotImplemented }

public enum CapabilityKind { Buttons, Touchpad, EdgeExtras, MicButton, AudioHaptics, BuiltInMic, Battery, HidRumble }

public enum CapabilityConfidence { Confirmed, Inferred, Unavailable }

public readonly record struct CapabilityLevel(CapabilityConfidence Confidence, CapabilityReason Reason = CapabilityReason.None)
{
    public static readonly CapabilityLevel Confirmed = new(CapabilityConfidence.Confirmed);
    public static readonly CapabilityLevel Inferred = new(CapabilityConfidence.Inferred);
    public static CapabilityLevel Unavailable(CapabilityReason r) => new(CapabilityConfidence.Unavailable, r);
    public bool Usable => Confidence != CapabilityConfidence.Unavailable;
}

public static class CapabilityText
{
    public static string Reason(CapabilityReason r, bool chinese) => r switch
    {
        CapabilityReason.NeedsWired => chinese ? "需要 DS5Dongle 或 USB 有线连接" : "Requires DS5Dongle or a wired USB connection",
        CapabilityReason.NotEdge => chinese ? "仅 DualSense Edge 支持" : "DualSense Edge only",
        CapabilityReason.EdgeNotForwarded => chinese
            ? "当前连接显示为普通 DualSense（0x0CE6），收不到 Edge 的 Fn / 背键：需要 DS5Dongle 或 USB 有线连接的 Edge"
            : "This connection shows a standard DualSense (0x0CE6) without Edge Fn / back paddles: requires DS5Dongle or a wired USB Edge",
        CapabilityReason.NotDualSense => chinese ? "此手柄不支持" : "Not available on this controller",
        CapabilityReason.StreamUntested => chinese ? "串流虚拟手柄：待实测" : "Streamed virtual pad: not tested yet",
        CapabilityReason.StreamDependsOnHost => chinese ? "取决于串流主机是否转发" : "Depends on the streaming host",
        CapabilityReason.NoAudioDevice => chinese ? "未找到手柄的音频设备" : "Controller audio device not found",
        CapabilityReason.NotReported => chinese ? "手柄未上报" : "Not reported by the controller",
        _ => chinese ? "暂不支持" : "Not supported yet"
    };

    public static string Title(CapabilityKind k, bool chinese) => k switch
    {
        CapabilityKind.Buttons => chinese ? "按键与摇杆" : "Buttons & sticks",
        CapabilityKind.Touchpad => chinese ? "触控板" : "Touchpad",
        CapabilityKind.EdgeExtras => chinese ? "背键与 Fn" : "Back paddles & Fn",
        CapabilityKind.MicButton => chinese ? "麦克风键" : "Mic button",
        CapabilityKind.AudioHaptics => chinese ? "HD 触感（四声道音频）" : "HD haptics (4-channel audio)",
        CapabilityKind.BuiltInMic => chinese ? "手柄麦克风" : "Built-in microphone",
        CapabilityKind.Battery => chinese ? "电量" : "Battery",
        _ => chinese ? "震动" : "Rumble"
    };
}

public sealed record PadObservations(
    bool SawEdgeBits = false, bool SawTouch = false, bool HapticAudioOutput = false,
    bool MicInput = false, bool BatteryReported = false, bool HidLive = false);

public sealed class PadCapabilities
{
    readonly Dictionary<CapabilityKind, CapabilityLevel> _levels = new();

    public PadTransport Transport { get; }
    public PadFamily Family { get; }

    PadCapabilities(PadTransport transport, PadFamily family) { Transport = transport; Family = family; }

    public CapabilityLevel Level(CapabilityKind kind) =>
        _levels.TryGetValue(kind, out var l) ? l : CapabilityLevel.Unavailable(CapabilityReason.NotImplemented);

    public static PadCapabilities Derive(PadFamily rawFamily, PadTransport transport, PadObservations o)
    {
        var family = rawFamily == PadFamily.DualSense && o.SawEdgeBits ? PadFamily.DualSenseEdge : rawFamily;
        var c = new PadCapabilities(transport, family);
        bool ds = family is PadFamily.DualSense or PadFamily.DualSenseEdge;
        bool stream = transport == PadTransport.StreamVirtual;
        bool wired = transport.IsWiredClass();
        var L = c._levels;
        L[CapabilityKind.Buttons] = CapabilityLevel.Confirmed;
        L[CapabilityKind.Touchpad] = !ds ? CapabilityLevel.Unavailable(CapabilityReason.NotDualSense)
            : o.SawTouch ? CapabilityLevel.Confirmed : stream ? CapabilityLevel.Inferred : CapabilityLevel.Confirmed;
        // Vibepollo exposes a standard DualSense (0x0CE6): an Edge behind it loses Fn / paddle bits.
        L[CapabilityKind.EdgeExtras] = family != PadFamily.DualSenseEdge
            ? CapabilityLevel.Unavailable(stream && ds ? CapabilityReason.EdgeNotForwarded : CapabilityReason.NotEdge)
            : o.SawEdgeBits ? CapabilityLevel.Confirmed : stream ? CapabilityLevel.Unavailable(CapabilityReason.StreamDependsOnHost) : CapabilityLevel.Inferred;
        L[CapabilityKind.MicButton] = !ds ? CapabilityLevel.Unavailable(CapabilityReason.NotDualSense) : stream ? CapabilityLevel.Inferred : CapabilityLevel.Confirmed;
        var noAudio = CapabilityLevel.Unavailable(wired ? CapabilityReason.NoAudioDevice : stream ? CapabilityReason.StreamUntested : CapabilityReason.NeedsWired);
        // Stream pads stay an observation away from "inferred" so live testing can light them up.
        L[CapabilityKind.AudioHaptics] = !ds ? CapabilityLevel.Unavailable(CapabilityReason.NotDualSense)
            : o.HapticAudioOutput ? (wired ? CapabilityLevel.Confirmed : CapabilityLevel.Inferred) : noAudio;
        L[CapabilityKind.BuiltInMic] = !ds ? CapabilityLevel.Unavailable(CapabilityReason.NotDualSense)
            : o.MicInput ? (wired ? CapabilityLevel.Confirmed : CapabilityLevel.Inferred) : noAudio;
        L[CapabilityKind.Battery] = o.BatteryReported ? CapabilityLevel.Confirmed
            : ds && !stream ? CapabilityLevel.Inferred : CapabilityLevel.Unavailable(CapabilityReason.NotReported);
        L[CapabilityKind.HidRumble] = !ds ? CapabilityLevel.Unavailable(CapabilityReason.NotDualSense)
            : o.HidLive ? (stream ? CapabilityLevel.Inferred : CapabilityLevel.Confirmed) : CapabilityLevel.Unavailable(CapabilityReason.NotReported);
        return c;
    }

    public IEnumerable<(CapabilityKind Kind, string Text, bool Usable)> Describe(bool chinese)
    {
        foreach (CapabilityKind k in Enum.GetValues<CapabilityKind>())
        {
            var l = Level(k);
            string title = CapabilityText.Title(k, chinese);
            yield return l.Confidence switch
            {
                CapabilityConfidence.Confirmed => (k, title, true),
                CapabilityConfidence.Inferred => (k, title + (chinese ? "（推定）" : " (assumed)"), true),
                _ => (k, title + ": " + CapabilityText.Reason(l.Reason, chinese), false)
            };
        }
    }
}

public enum FeedbackIntent { Click, Tick, Confirm, ModeChange, MouseOn, GamepadMode, Thock }

public enum FeedbackRenderer { AudioHaptics, HidRumble, None }

public static class FeedbackRouting
{
    public static FeedbackRenderer Renderer(PadCapabilities? caps, bool hapticsOn, bool audioReady)
    {
        if (!hapticsOn || caps == null) return FeedbackRenderer.None;
        if (caps.Level(CapabilityKind.AudioHaptics).Usable && audioReady) return FeedbackRenderer.AudioHaptics;
        if (caps.Level(CapabilityKind.HidRumble).Usable) return FeedbackRenderer.HidRumble;
        return FeedbackRenderer.None;
    }
}

/// <summary>Damped-spring HD haptics pulses for channels 3/4 of the controller's 4-channel audio device.</summary>
public static class HapticWaveform
{
    public const double SampleRate = 48_000;
    public const double MaxDuration = 0.060;

    public readonly record struct Spec(double Freq, double Tau, double Amp, double Duration, double ReboundAt = 0, double ReboundScale = 0);

    public static Spec For(FeedbackIntent intent) => intent switch
    {
        FeedbackIntent.Click => new(190, 0.006, 0.55, 0.025),
        FeedbackIntent.Tick => new(210, 0.004, 0.35, 0.016),
        FeedbackIntent.Confirm => new(175, 0.008, 0.65, 0.035),
        FeedbackIntent.ModeChange => new(180, 0.008, 0.60, 0.035),
        FeedbackIntent.MouseOn => new(180, 0.010, 0.90, 0.060, 0.045, 0.35),
        FeedbackIntent.GamepadMode => new(160, 0.012, 0.80, 0.050),
        _ => new(165, 0.010, 0.85, 0.045)
    };

    public static float[] Synthesize(FeedbackIntent intent, double rate = SampleRate)
    {
        var s = For(intent);
        int n = (int)Math.Round(Math.Min(s.Duration, MaxDuration) * rate);
        var output = new float[Math.Max(0, n)];
        for (int i = 0; i < n; i++)
        {
            double t = i / rate;
            double v = s.Amp * Math.Exp(-t / s.Tau) * Math.Sin(2 * Math.PI * s.Freq * t);
            if (s.ReboundScale > 0 && t >= s.ReboundAt)
            {
                double u = t - s.ReboundAt;
                v += s.Amp * s.ReboundScale * Math.Exp(-u / s.Tau) * Math.Sin(2 * Math.PI * s.Freq * u);
            }
            double fade = Math.Min(1.0, (n - 1 - i) / (rate * 0.002));
            output[i] = (float)Math.Clamp(v * fade, -1, 1);
        }
        return output;
    }

    public static float[] Interleave(float[] mono, int channels, IReadOnlyList<int> hapticChannels)
    {
        if (channels <= 0) return Array.Empty<float>();
        var output = new float[mono.Length * channels];
        for (int i = 0; i < mono.Length; i++)
            foreach (int ch in hapticChannels)
                if (ch >= 0 && ch < channels) output[i * channels + ch] = mono[i];
        return output;
    }

    public static int[]? HapticChannels(int outputChannels) => outputChannels >= 4 ? new[] { 2, 3 } : null;
}

public static class ControllerAudio
{
    public static readonly string[] NameMarkers = { "dualsense", "wireless controller", "ds5", "pico" };

    public static bool IsController(string friendlyName) =>
        NameMarkers.Any(m => friendlyName.Contains(m, StringComparison.OrdinalIgnoreCase));
}

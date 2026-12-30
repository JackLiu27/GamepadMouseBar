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

public enum FeedbackIntent { Click, Tick, Confirm, ModeChange, MouseOn, GamepadMode, Thock, VoiceOn, VoiceOff, AppLaunch }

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

/// <summary>HD haptics pulses for channels 3/4 of the controller's 4-channel audio device.
/// "Q弹" model: near-instant attack, a strong resonant 75-95 Hz fundamental with a short pitch
/// drop (the bouncy kick), a 190-240 Hz transient snap over the first 8-12 ms, tanh soft
/// saturation and a clean tail that ends at exactly 0.</summary>
public static class HapticWaveform
{
    public const double SampleRate = 48_000;
    public const double MaxDuration = 0.200;
    /// <summary>Soft-saturation drive: y = tanh(Drive * x); never exceeds 1, so no hard clipping.</summary>
    public const double Drive = 1.8;
    /// <summary>sin^2 taper at the end of every pulse and of the whole waveform: ends exactly at 0.</summary>
    public const double TailFade = 0.003;

    /// <summary>
    /// One "Q弹" pulse. Same formula and constants as macOS (Sources/padmodel.swift HapticWaveform):
    /// attack sin^2 ramp, pitch freq*(1+Bend*exp(-t/BendTau)) onto the resonant 75-95 Hz body
    /// exp(-t/Tau)*sin(phase), plus the 190-240 Hz snap HarmonicMix*(1-t/HarmonicDuration)^2*sin(..)
    /// for the first 8-12 ms; pulses are summed, then tanh(Drive*x) with a final tail taper.
    /// </summary>
    public readonly record struct Pulse(double Offset, double Freq, double Bend, double BendTau,
        double HarmonicFreq, double HarmonicDuration, double HarmonicMix, double Tau, double Amp,
        double Duration, double AttackRamp);
    public readonly record struct Spec(Pulse[] Pulses, double TotalDuration);

    public static Spec For(FeedbackIntent intent) => intent switch
    {
        // bouncy crisp double tap, rising
        FeedbackIntent.MouseOn => new(new[] {
            new Pulse(0.000, 80, 0.30, 0.006, 200, 0.010, 0.45, 0.014, 0.92, 0.040, 0.0006),
            new Pulse(0.062, 92, 0.35, 0.006, 230, 0.010, 0.50, 0.016, 1.00, 0.046, 0.0006)
        }, 0.108),
        // solid deep single thump
        FeedbackIntent.GamepadMode => new(new[] {
            new Pulse(0, 75, 0.25, 0.008, 190, 0.008, 0.30, 0.022, 1.00, 0.060, 0.0008)
        }, 0.060),
        // bright crisp springy pop
        FeedbackIntent.VoiceOn => new(new[] {
            new Pulse(0, 95, 0.40, 0.005, 240, 0.012, 0.60, 0.012, 0.97, 0.036, 0.0005)
        }, 0.036),
        // softer downward settle (slow pitch glide down onto a low body)
        FeedbackIntent.VoiceOff => new(new[] {
            new Pulse(0, 78, 0.50, 0.015, 190, 0.008, 0.25, 0.018, 0.80, 0.046, 0.0008)
        }, 0.046),
        // tight mechanical tap with a small springy rebound
        FeedbackIntent.AppLaunch => new(new[] {
            new Pulse(0.000, 90, 0.35, 0.006, 230, 0.010, 0.55, 0.012, 0.98, 0.030, 0.0006),
            new Pulse(0.034, 82, 0.25, 0.006, 205, 0.008, 0.35, 0.010, 0.55, 0.022, 0.0006)
        }, 0.056),
        // shortest, tightest mechanical tap
        FeedbackIntent.Click => new(new[] {
            new Pulse(0, 90, 0.30, 0.005, 225, 0.008, 0.50, 0.010, 0.95, 0.030, 0.0005)
        }, 0.030),
        // fuller, longer tap with a longer snap
        FeedbackIntent.Confirm => new(new[] {
            new Pulse(0, 85, 0.30, 0.006, 215, 0.012, 0.45, 0.016, 1.00, 0.042, 0.0006)
        }, 0.042),
        // light crisp micro-detent
        FeedbackIntent.Tick => new(new[] {
            new Pulse(0, 95, 0.25, 0.004, 240, 0.008, 0.55, 0.006, 0.72, 0.020, 0.0005)
        }, 0.020),
        // distinct two-part: tap, then a lower answer
        FeedbackIntent.ModeChange => new(new[] {
            new Pulse(0.000, 85, 0.30, 0.005, 215, 0.008, 0.45, 0.010, 0.95, 0.030, 0.0006),
            new Pulse(0.055, 78, 0.30, 0.006, 195, 0.008, 0.35, 0.012, 0.88, 0.032, 0.0006)
        }, 0.087),
        // deeper, thicker mechanical key tap
        _ => new(new[] {
            new Pulse(0, 80, 0.30, 0.006, 200, 0.010, 0.40, 0.014, 0.98, 0.038, 0.0006)
        }, 0.038),
    };

    /// <summary>sin^2 taper: 0 at remaining &lt;= 0, 1 at remaining &gt;= width.</summary>
    public static double Taper(double remaining, double width)
    {
        if (width <= 0 || remaining >= width) return 1;
        if (remaining <= 0) return 0;
        double s = Math.Sin(0.5 * Math.PI * remaining / width);
        return s * s;
    }

    public static float[] Synthesize(FeedbackIntent intent, double rate = SampleRate)
    {
        var s = For(intent);
        int total = (int)Math.Round(Math.Min(s.TotalDuration, MaxDuration) * rate);
        if (total <= 0) return Array.Empty<float>();
        var x = new double[total];
        foreach (var p in s.Pulses)
        {
            int start = (int)Math.Round(p.Offset * rate);
            int n = (int)Math.Round(p.Duration * rate);
            for (int i = 0; i < n; i++)
            {
                int pos = start + i;
                if (pos >= total) break;
                double t = i / rate;
                double attack = Taper(t, p.AttackRamp);
                double phase = 2 * Math.PI * p.Freq * (t + p.Bend * p.BendTau * (1 - Math.Exp(-t / p.BendTau)));
                double body = Math.Exp(-t / p.Tau) * Math.Sin(phase);
                double snap = 0;
                if (t < p.HarmonicDuration)
                {
                    double r = 1 - t / p.HarmonicDuration;
                    snap = p.HarmonicMix * r * r * Math.Sin(2 * Math.PI * p.HarmonicFreq * t);
                }
                double end = Taper((n - 1 - i) / rate, TailFade);
                x[pos] += p.Amp * attack * end * (body + snap);
            }
        }
        var output = new float[total];
        for (int i = 0; i < total; i++)
        {
            double y = Math.Tanh(Drive * x[i]) * Taper((total - 1 - i) / rate, TailFade);
            output[i] = (float)Math.Clamp(y, -1, 1);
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

/// <summary>
/// Pure builder for the DualSense USB output report 0x02 that switches the controller
/// between rumble-emulation and audio-haptics modes. Unit-testable, no I/O.
/// </summary>
public static class DualSenseHapticsReport
{
    public const int UsbReportSize = 63;

    /// <summary>
    /// USB report 0x02 that re-enables audio-haptics mode (exits rumble emulation).
    /// Evidence: hid-playstation.c COMPATIBLE_VIBRATION = BIT(0), SDL "Enable rumble emulation"
    /// = 0x01, Rami Sabbagh: "setting [0x01] by itself will allow rumble to gracefully
    /// terminate and then re-enable audio haptics". 0x02 alone DISABLES audio haptics.
    /// Common-block offsets (after the report-ID byte at [0]):
    ///   [1] valid_flag0  0x01 = COMPATIBLE_VIBRATION (graceful rumble stop, re-enables haptics)
    ///   [3],[4] motor bytes = 0 (no rumble)
    /// valid_flag1 / MuteControl are NOT set: they control audio/mic muting broadly.
    /// </summary>
    public static byte[] EnableAudioHapticsUsb()
    {
        var report = new byte[UsbReportSize];
        report[0] = 0x02;
        report[1] = 0x01;
        return report;
    }

    public static bool IsEnableAudioHaptics(ReadOnlySpan<byte> report)
    {
        if (report.Length < 5 || report[0] != 0x02) return false;
        return report[1] == 0x01 && report[3] == 0 && report[4] == 0;
    }

    public static bool IsRumbleMode(ReadOnlySpan<byte> report)
    {
        if (report.Length < 2 || report[0] != 0x02) return false;
        return (report[1] & 0x03) == 0x03;
    }
}

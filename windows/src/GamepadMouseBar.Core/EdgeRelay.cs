using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GamepadMouseBar.Core;

public enum EdgeRelayPacketType
{
    VoiceDown,
    VoiceUp,
    ToggleMode,
    FnSlot,
    Ping,
    Pong,
    /// <summary>Recognized dictation text to type at the caret (Mac speech relay).</summary>
    TypeText,
    /// <summary>Mac speech relay state for the HUD: listening / processing / done / error.</summary>
    VoiceStatus,
    // Protocol level 2 (Edge Relay v2, protocol/edge-relay.json). A level-1 peer decodes these as
    // unknown and drops them (never an error), so old / new Mac and PC stay compatible.
    /// <summary>PC -> Mac reply to a ping: controllers, mouse_mode, service_state, version, ...</summary>
    PcStatus,
    /// <summary>PC -> Mac: one type_text chunk (msg_id) arrived.</summary>
    TypeTextAck,
    /// <summary>Mac -> PC: emergency remote mouse on / off (enabled), repeated as keepalive.</summary>
    RemoteMode,
    /// <summary>Mac -> PC: relative pointer move (dx, dy pixels).</summary>
    RemoteMove,
    /// <summary>Mac -> PC: mouse button (button left / right / middle, down).</summary>
    RemoteClick,
    /// <summary>Mac -> PC: wheel (dx, dy WHEEL_DELTA units; dy &gt; 0 scrolls up).</summary>
    RemoteScroll,
    /// <summary>Mac -> PC: one allowlisted key tap (key, <see cref="EdgeRelayRemoteKeys"/>).</summary>
    RemoteKey,
}

public sealed class EdgeRelayPacket
{
    public int Version { get; init; } = 1;
    public EdgeRelayPacketType Type { get; init; }
    public string? Slot { get; init; }
    public double Timestamp { get; init; }
    public ulong Sequence { get; init; }
    public string? Sender { get; init; }
    /// <summary>type_text: UTF-8 text to type (at most <see cref="EdgeRelayCodec.MaxTextBytes"/> bytes per packet).</summary>
    public string? Text { get; init; }
    /// <summary>type_text: retransmits of one chunk share it (new seq / ts each), so it is typed once.</summary>
    public string? MsgId { get; init; }
    /// <summary>voice_status: listening / partial / processing / done / error.</summary>
    public string? State { get; init; }
    /// <summary>voice_status: optional preview of the recognized text (done: short; partial: the live
    /// transcript, at most <see cref="EdgeRelayCodec.MaxLivePreviewBytes"/> UTF-8 bytes).</summary>
    public string? Preview { get; init; }
    /// <summary>voice_status: optional short error hint.</summary>
    public string? Reason { get; init; }

    // ---- Level-2 fields (all optional on the wire). Wire keys in CanonicalJson. ----
    /// <summary>remote_click: left / right / middle.</summary>
    public string? Button { get; init; }
    /// <summary>pc_status: usable controllers on the PC.</summary>
    public int? Controllers { get; init; }
    /// <summary>remote_click: press / release.</summary>
    public bool? Down { get; init; }
    /// <summary>remote_move (pixels) / remote_scroll (WHEEL_DELTA units).</summary>
    public int? Dx { get; init; }
    public int? Dy { get; init; }
    /// <summary>remote_mode.</summary>
    public bool? Enabled { get; init; }
    /// <summary>pc_status (wire "hid_err"): last HID open error while no pad is present.</summary>
    public int? HidError { get; init; }
    /// <summary>remote_key.</summary>
    public string? Key { get; init; }
    /// <summary>pc_status (wire "mouse_mode").</summary>
    public bool? MouseMode { get; init; }
    /// <summary>pc_status (wire "ping_seq"): seq of the ping it answers.</summary>
    public ulong? PingSeq { get; init; }
    /// <summary>pc_status: emergency remote input accepted for the pinging sender right now.</summary>
    public bool? Remote { get; init; }
    /// <summary>pc_status (wire "service_state"): ok / degraded / not_installed.</summary>
    public string? ServiceState { get; init; }
    /// <summary>voice_status (level 3): the Mac's voice session id (increasing per sender); lets the PC
    /// drop late updates of an older session and start a new one even if its listening was lost.</summary>
    public int? Session { get; init; }
    /// <summary>type_text_ack: accepted / duplicate / rejected.</summary>
    public string? Status { get; init; }
    /// <summary>pc_status (wire "version"): app version. <see cref="Version"/> is the wire version "v".</summary>
    public string? AppVersion { get; init; }
}

public sealed class EdgeRelayConfig
{
    public const int DefaultPort = 47891;

    [JsonPropertyName("edgeRelay.enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("edgeRelay.port")]
    public int Port { get; set; } = DefaultPort;

    [JsonPropertyName("edgeRelay.secret")]
    public string Secret { get; set; } = "";

    public bool IsValid => Enabled && !string.IsNullOrWhiteSpace(Secret) && Port > 0 && Port <= 65535;

    public void Normalize()
    {
        if (Port <= 0 || Port > 65535) Port = DefaultPort;
        Secret = Secret?.Trim() ?? "";
    }
}

public static class EdgeRelayCodec
{
    /// <summary>The one table of wire type names (protocol/edge-relay.json "messages").</summary>
    static readonly (EdgeRelayPacketType Type, string Wire)[] TypeTable =
    {
        (EdgeRelayPacketType.VoiceDown, "voice_down"),
        (EdgeRelayPacketType.VoiceUp, "voice_up"),
        (EdgeRelayPacketType.ToggleMode, "toggle_mode"),
        (EdgeRelayPacketType.FnSlot, "fn_slot"),
        (EdgeRelayPacketType.Ping, "ping"),
        (EdgeRelayPacketType.Pong, "pong"),
        (EdgeRelayPacketType.TypeText, "type_text"),
        (EdgeRelayPacketType.VoiceStatus, "voice_status"),
        (EdgeRelayPacketType.PcStatus, "pc_status"),
        (EdgeRelayPacketType.TypeTextAck, "type_text_ack"),
        (EdgeRelayPacketType.RemoteMode, "remote_mode"),
        (EdgeRelayPacketType.RemoteMove, "remote_move"),
        (EdgeRelayPacketType.RemoteClick, "remote_click"),
        (EdgeRelayPacketType.RemoteScroll, "remote_scroll"),
        (EdgeRelayPacketType.RemoteKey, "remote_key"),
    };

    /// <summary>Every wire type name, in enum order.</summary>
    public static IReadOnlyList<string> WireTypes { get; } = TypeTable.Select(t => t.Wire).ToArray();

    /// <summary>A type_text packet carries at most this many UTF-8 bytes of text (the Mac chunks longer text).</summary>
    public const int MaxTextBytes = 900;
    /// <summary>voice_status preview / reason are cut to this many characters.</summary>
    public const int MaxStatusChars = 120;
    /// <summary>voice_status partial: the live transcript (tail) is at most this many UTF-8 bytes.</summary>
    public const int MaxLivePreviewBytes = 1200;
    /// <summary>The Mac sends a changed live transcript at most this often (~6.7 per second).</summary>
    public const double LivePreviewMinIntervalSeconds = 0.15;

    public static string TypeToString(EdgeRelayPacketType type)
    {
        foreach (var (t, wire) in TypeTable) if (t == type) return wire;
        return "unknown";
    }

    public static EdgeRelayPacketType? StringToType(string s)
    {
        foreach (var (t, wire) in TypeTable) if (string.Equals(wire, s, StringComparison.Ordinal)) return t;
        return null;
    }

    public static string CanonicalJson(EdgeRelayPacket p)
    {
        var sb = new StringBuilder(128);
        sb.Append('{');
        bool first = true;
        void Comma() { if (!first) sb.Append(','); first = false; }

        // Keys in ordinal order (protocol/edge-relay.json): button controllers down dx dy enabled
        // hid_err key mouse_mode msg_id ping_seq preview reason remote sender seq service_state session
        // slot state status text ts type v version. Level-1 packets set none of the level-2 fields, so
        // they encode exactly as before.
        void Str(string key, string? value)
        {
            if (value == null) return;
            Comma(); sb.Append('"').Append(key).Append("\":\""); sb.Append(EscapeJson(value)); sb.Append('"');
        }
        void Int(string key, long? value)
        {
            if (value == null) return;
            Comma(); sb.Append('"').Append(key).Append("\":"); sb.Append(value.Value.ToString(CultureInfo.InvariantCulture));
        }
        void Bool(string key, bool? value)
        {
            if (value == null) return;
            Comma(); sb.Append('"').Append(key).Append("\":"); sb.Append(value.Value ? "true" : "false");
        }

        Str("button", p.Button);
        Int("controllers", p.Controllers);
        Bool("down", p.Down);
        Int("dx", p.Dx);
        Int("dy", p.Dy);
        Bool("enabled", p.Enabled);
        Int("hid_err", p.HidError);
        Str("key", p.Key);
        Bool("mouse_mode", p.MouseMode);
        Str("msg_id", p.MsgId);
        if (p.PingSeq is ulong ps) { Comma(); sb.Append("\"ping_seq\":"); sb.Append(ps.ToString(CultureInfo.InvariantCulture)); }
        Str("preview", p.Preview);
        Str("reason", p.Reason);
        Bool("remote", p.Remote);
        Str("sender", p.Sender);
        Comma(); sb.Append("\"seq\":"); sb.Append(p.Sequence.ToString(CultureInfo.InvariantCulture));
        Str("service_state", p.ServiceState);
        Int("session", p.Session);
        Str("slot", p.Slot);
        Str("state", p.State);
        Str("status", p.Status);
        Str("text", p.Text);
        Comma(); sb.Append("\"ts\":"); sb.Append(p.Timestamp.ToString("F3", CultureInfo.InvariantCulture));
        Comma(); sb.Append("\"type\":\""); sb.Append(TypeToString(p.Type)); sb.Append('"');
        Comma(); sb.Append("\"v\":"); sb.Append(p.Version.ToString(CultureInfo.InvariantCulture));
        Str("version", p.AppVersion);
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>
    /// Same bytes as the Mac (EdgeRelayCodec.escapeJSON): \" \\ \n \r \t, every other control
    /// character below U+0020 as \u00xx (lowercase hex), everything else (CJK, emoji, '/') raw UTF-8.
    /// Strings without control characters escape exactly as before.
    /// </summary>
    public static string EscapeJson(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u00").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    public static byte[] Encode(EdgeRelayPacket packet, string hmacHex)
    {
        string json = CanonicalJson(packet);
        return Encoding.UTF8.GetBytes(json + "\n" + hmacHex);
    }

    public static (string Json, string Hmac)? Split(byte[] data, int length)
    {
        string str = Encoding.UTF8.GetString(data, 0, length);
        int idx = str.LastIndexOf('\n');
        if (idx < 1) return null;
        string json = str[..idx];
        string hmac = str[(idx + 1)..];
        if (json.Length == 0 || hmac.Length == 0) return null;
        return (json, hmac);
    }

    /// <summary>
    /// Null for an unknown type, a wrong wire version, malformed JSON or a type missing its required
    /// fields (the packet is ignored; never an exception). An optional field of the wrong JSON type
    /// is treated as absent, exactly like the Mac (protocol/edge-relay.json "non_string_optional_fields").
    /// </summary>
    public static EdgeRelayPacket? Decode(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Decode(doc.RootElement);
        }
        catch { return null; }
    }

    public static EdgeRelayPacket? Decode(JsonElement root)
    {
        try
        {
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number
                || !vEl.TryGetInt32(out int v) || v != 1) return null;
            if (!root.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String) return null;
            var type = StringToType(typeEl.GetString() ?? "");
            if (type == null) return null;
            if (!root.TryGetProperty("ts", out var tsEl) || tsEl.ValueKind != JsonValueKind.Number || !tsEl.TryGetDouble(out double ts)
                || !double.IsFinite(ts)) return null;
            if (!root.TryGetProperty("seq", out var seqEl) || !TryGetSeq(seqEl, out ulong seq)) return null;

            string? Str(string key) => root.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
            int? Int(string key) => root.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int n) ? n : null;
            bool? Bool(string key) => root.TryGetProperty(key, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : null;
            ulong? ULong(string key) => root.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetUInt64(out ulong n) ? n : null;

            var p = new EdgeRelayPacket
            {
                Version = 1,
                Type = type.Value,
                Slot = Str("slot"),
                Timestamp = ts,
                Sequence = seq,
                Sender = Str("sender"),
                Text = Str("text"),
                MsgId = Str("msg_id"),
                State = Str("state"),
                Preview = Str("preview"),
                Reason = Str("reason"),
                Button = Str("button"),
                Controllers = Int("controllers"),
                Down = Bool("down"),
                Dx = Int("dx"),
                Dy = Int("dy"),
                Enabled = Bool("enabled"),
                HidError = Int("hid_err"),
                Key = Str("key"),
                MouseMode = Bool("mouse_mode"),
                PingSeq = ULong("ping_seq"),
                Remote = Bool("remote"),
                ServiceState = Str("service_state"),
                Session = Int("session"),
                Status = Str("status"),
                AppVersion = Str("version"),
            };
            return HasRequiredFields(p) ? p : null;
        }
        catch { return null; }
    }

    static bool TryGetSeq(JsonElement el, out ulong seq)
    {
        seq = 0;
        if (el.ValueKind != JsonValueKind.Number) return false;
        if (el.TryGetUInt64(out seq)) return true;
        // The Mac never sends a fractional seq, but its decoder accepts an integral double: same here.
        if (el.TryGetDouble(out double d) && double.IsFinite(d) && d >= 0 && d < 1.8e19 && Math.Floor(d) == d)
        {
            seq = (ulong)d;
            return true;
        }
        return false;
    }

    /// <summary>protocol/edge-relay.json "messages[].required".</summary>
    public static bool HasRequiredFields(EdgeRelayPacket p) => p.Type switch
    {
        EdgeRelayPacketType.TypeText => p.Text != null && !string.IsNullOrEmpty(p.MsgId),
        EdgeRelayPacketType.VoiceStatus => !string.IsNullOrEmpty(p.State),
        EdgeRelayPacketType.PcStatus => p.Controllers != null && p.MouseMode != null && p.ServiceState != null && p.AppVersion != null,
        EdgeRelayPacketType.TypeTextAck => !string.IsNullOrEmpty(p.MsgId),
        EdgeRelayPacketType.RemoteMode => p.Enabled != null,
        EdgeRelayPacketType.RemoteMove or EdgeRelayPacketType.RemoteScroll => p.Dx != null && p.Dy != null,
        EdgeRelayPacketType.RemoteClick => p.Button != null && p.Down != null,
        EdgeRelayPacketType.RemoteKey => p.Key != null,
        _ => true,
    };
}

public static class EdgeRelayHmac
{
    public static string Compute(string json, string secret)
    {
        byte[] key = Encoding.UTF8.GetBytes(secret);
        byte[] data = Encoding.UTF8.GetBytes(json);
        using var hmac = new HMACSHA256(key);
        byte[] hash = hmac.ComputeHash(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool Verify(string json, string claimedHex, string secret)
    {
        string expected = Compute(json, secret);
        byte[] a = Encoding.UTF8.GetBytes(expected);
        byte[] b = Encoding.UTF8.GetBytes(claimedHex.ToLowerInvariant());
        if (a.Length != b.Length) return false;
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}

public static class EdgeRelayNetwork
{
    public static bool IsPrivateIP(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;

        int zoneIdx = address.IndexOf('%');
        string addr = zoneIdx >= 0 ? address[..zoneIdx] : address;

        if (!IPAddress.TryParse(addr, out var ip)) return false;

        if (ip.IsIPv6LinkLocal) return true;

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            byte[] bytes = ip.GetAddressBytes();
            if (bytes[0] == 10) return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            if (bytes[0] == 127) return true;
            if (bytes[0] == 169 && bytes[1] == 254) return true;
            if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) return true;
            return false;
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            byte[] bytes = ip.GetAddressBytes();
            if ((bytes[0] & 0xFE) == 0xFC) return true;
            if (ip.IsIPv4MappedToIPv6)
            {
                var mapped = ip.MapToIPv4();
                return IsPrivateIP(mapped.ToString());
            }
            return false;
        }

        return false;
    }
}

public sealed class EdgeRelayReplayWindow
{
    readonly double _maxAgeSec;
    readonly Dictionary<string, (ulong Seq, double LastSeen)> _entries = new(StringComparer.Ordinal);
    /// <summary>Senders remembered (protocol/edge-relay.json "replay_window_entries").</summary>
    public const int Capacity = 64;
    /// <summary>|ts − now| limit (protocol/edge-relay.json "timestamp_window_seconds").</summary>
    public const double DefaultMaxAgeSeconds = 30.0;
    const int MaxEntries = Capacity;

    public EdgeRelayReplayWindow(double maxAgeSec = DefaultMaxAgeSeconds)
    {
        _maxAgeSec = maxAgeSec;
    }

    public enum Result { Ok, TimestampTooOld, TimestampTooNew, SequenceReplay }

    public Result Check(string? sender, double timestamp, ulong sequence, double now)
    {
        double age = now - timestamp;
        if (age > _maxAgeSec) return Result.TimestampTooOld;
        if (age < -_maxAgeSec) return Result.TimestampTooNew;

        string key = string.IsNullOrEmpty(sender) ? "_default" : sender;
        if (_entries.TryGetValue(key, out var prev) && sequence <= prev.Seq)
            return Result.SequenceReplay;
        _entries[key] = (sequence, now);
        if (_entries.Count > MaxEntries) Evict(now);
        return Result.Ok;
    }

    void Evict(double now)
    {
        var stale = new List<string>();
        foreach (var kv in _entries)
            if (now - kv.Value.LastSeen > _maxAgeSec * 4) stale.Add(kv.Key);
        foreach (var k in stale) _entries.Remove(k);
        if (_entries.Count > MaxEntries)
        {
            var sorted = _entries.OrderBy(kv => kv.Value.LastSeen).Take(_entries.Count - MaxEntries).Select(kv => kv.Key).ToList();
            foreach (var k in sorted) _entries.Remove(k);
        }
    }

    public void Reset() => _entries.Clear();
}

/// <summary>
/// type_text deduplication: the Mac sends every chunk 3 times (fresh seq / ts, same msg_id) so a
/// lost UDP datagram never loses text. The replay window accepts each copy (its seq is higher); this
/// ring of the last <see cref="Capacity"/> (sender, msg_id) pairs makes sure the text is typed once.
/// </summary>
public sealed class EdgeRelayMsgIdDedup
{
    public const int Capacity = 64;
    readonly Queue<string> _order = new();
    readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    readonly object _gate = new();

    /// <summary>True the first time (sender, msgId) is seen; false for a retransmit (or an empty id).</summary>
    public bool TryAccept(string? sender, string? msgId)
    {
        if (string.IsNullOrEmpty(msgId)) return false;
        string key = (sender ?? "") + "\n" + msgId;
        lock (_gate)
        {
            if (_seen.Contains(key)) return false;
            _seen.Add(key);
            _order.Enqueue(key);
            while (_order.Count > Capacity) _seen.Remove(_order.Dequeue());
            return true;
        }
    }

    public int Count { get { lock (_gate) return _order.Count; } }
}

public static class EdgeRelayTestVector
{
    public static readonly EdgeRelayPacket Packet = new()
    {
        Version = 1,
        Type = EdgeRelayPacketType.FnSlot,
        Slot = "up",
        Timestamp = 1735500000.000,
        Sequence = 42,
        Sender = "mac-mini",
    };
    public const string Secret = "test-shared-secret-2024";
    public const string ExpectedCanonicalJson =
        "{\"sender\":\"mac-mini\",\"seq\":42,\"slot\":\"up\",\"ts\":1735500000.000,\"type\":\"fn_slot\",\"v\":1}";
    public const string ExpectedHmac =
        "4fb6f10c06cd69de0e29af3cd8aa9334612bd8a3402dd7dfd8db8ebb2466cb1b";
}

/// <summary>Cross-platform vectors for the speech relay packets (same constants in Sources/edgerelay.swift).</summary>
public static class EdgeRelaySpeechTestVector
{
    public const string Secret = EdgeRelayTestVector.Secret;
    public const string TypeTextText = "你好，世界！Hi \"GMB\" \\ 1\n2\t3\u0001😀";
    public static readonly EdgeRelayPacket TypeText = new()
    {
        Version = 1,
        Type = EdgeRelayPacketType.TypeText,
        Text = TypeTextText,
        MsgId = "a1b2c3-0",
        Timestamp = 1735500000.250,
        Sequence = 43,
        Sender = "mac-mini",
    };
    public const string TypeTextCanonicalJson =
        "{\"msg_id\":\"a1b2c3-0\",\"sender\":\"mac-mini\",\"seq\":43,\"text\":\"你好，世界！Hi \\\"GMB\\\" \\\\ 1\\n2\\t3\\u0001😀\",\"ts\":1735500000.250,\"type\":\"type_text\",\"v\":1}";
    public const string TypeTextHmac = "8b1d1cf7c206b95ea06eb265f71cd414a6765e12ab7771256ad3e458060562ac";

    public static readonly EdgeRelayPacket VoiceStatus = new()
    {
        Version = 1,
        Type = EdgeRelayPacketType.VoiceStatus,
        State = "done",
        Preview = "已输入：你好",
        Timestamp = 1735500000.500,
        Sequence = 44,
        Sender = "mac-mini",
    };
    public const string VoiceStatusCanonicalJson =
        "{\"preview\":\"已输入：你好\",\"sender\":\"mac-mini\",\"seq\":44,\"state\":\"done\",\"ts\":1735500000.500,\"type\":\"voice_status\",\"v\":1}";
    public const string VoiceStatusHmac = "5f43e6dc196980ca5557bc6690755bc31bf440181ff135a3c1ca5eabb04a4b2e";
}

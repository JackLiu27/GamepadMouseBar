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
    /// <summary>voice_status: listening / processing / done / error.</summary>
    public string? State { get; init; }
    /// <summary>voice_status: optional short preview of the recognized text.</summary>
    public string? Preview { get; init; }
    /// <summary>voice_status: optional short error hint.</summary>
    public string? Reason { get; init; }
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
    static readonly string[] TypeStrings = { "voice_down", "voice_up", "toggle_mode", "fn_slot", "ping", "pong", "type_text", "voice_status" };

    /// <summary>A type_text packet carries at most this many UTF-8 bytes of text (the Mac chunks longer text).</summary>
    public const int MaxTextBytes = 900;
    /// <summary>voice_status preview / reason are cut to this many characters.</summary>
    public const int MaxStatusChars = 120;

    public static string TypeToString(EdgeRelayPacketType type) => TypeStrings[(int)type];

    public static EdgeRelayPacketType? StringToType(string s) => s switch
    {
        "voice_down" => EdgeRelayPacketType.VoiceDown,
        "voice_up" => EdgeRelayPacketType.VoiceUp,
        "toggle_mode" => EdgeRelayPacketType.ToggleMode,
        "fn_slot" => EdgeRelayPacketType.FnSlot,
        "ping" => EdgeRelayPacketType.Ping,
        "pong" => EdgeRelayPacketType.Pong,
        "type_text" => EdgeRelayPacketType.TypeText,
        "voice_status" => EdgeRelayPacketType.VoiceStatus,
        _ => null,
    };

    public static string CanonicalJson(EdgeRelayPacket p)
    {
        var sb = new StringBuilder(128);
        sb.Append('{');
        bool first = true;
        void Comma() { if (!first) sb.Append(','); first = false; }

        // Keys in ordinal order: msg_id preview reason sender seq slot state text ts type v.
        void Str(string key, string? value)
        {
            if (value == null) return;
            Comma(); sb.Append('"').Append(key).Append("\":\""); sb.Append(EscapeJson(value)); sb.Append('"');
        }

        Str("msg_id", p.MsgId);
        Str("preview", p.Preview);
        Str("reason", p.Reason);
        Str("sender", p.Sender);
        Comma(); sb.Append("\"seq\":"); sb.Append(p.Sequence);
        Str("slot", p.Slot);
        Str("state", p.State);
        Str("text", p.Text);
        Comma(); sb.Append("\"ts\":"); sb.Append(p.Timestamp.ToString("F3", CultureInfo.InvariantCulture));
        Comma(); sb.Append("\"type\":\""); sb.Append(TypeToString(p.Type)); sb.Append('"');
        Comma(); sb.Append("\"v\":"); sb.Append(p.Version);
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

    public static EdgeRelayPacket? Decode(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("v", out var vEl) || vEl.GetInt32() != 1) return null;
            if (!root.TryGetProperty("type", out var typeEl)) return null;
            var type = StringToType(typeEl.GetString() ?? "");
            if (type == null) return null;
            if (!root.TryGetProperty("ts", out var tsEl)) return null;
            if (!root.TryGetProperty("seq", out var seqEl)) return null;

            string? slot = root.TryGetProperty("slot", out var slotEl) ? slotEl.GetString() : null;
            string? sender = root.TryGetProperty("sender", out var senderEl) ? senderEl.GetString() : null;
            string? Opt(string key) => root.TryGetProperty(key, out var el) ? el.GetString() : null;
            string? text = Opt("text"), msgId = Opt("msg_id"), state = Opt("state");
            // New types need their payload; an incomplete one is dropped like any malformed packet.
            if (type == EdgeRelayPacketType.TypeText && (text == null || string.IsNullOrEmpty(msgId))) return null;
            if (type == EdgeRelayPacketType.VoiceStatus && string.IsNullOrEmpty(state)) return null;

            return new EdgeRelayPacket
            {
                Version = 1,
                Type = type.Value,
                Slot = slot,
                Timestamp = tsEl.GetDouble(),
                Sequence = seqEl.GetUInt64(),
                Sender = sender,
                Text = text,
                MsgId = msgId,
                State = state,
                Preview = Opt("preview"),
                Reason = Opt("reason"),
            };
        }
        catch { return null; }
    }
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
    const int MaxEntries = 64;

    public EdgeRelayReplayWindow(double maxAgeSec = 30.0)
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

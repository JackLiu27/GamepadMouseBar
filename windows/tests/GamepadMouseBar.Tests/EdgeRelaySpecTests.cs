using System.Text.Json;
using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>
/// Loads protocol/edge-relay.json, the single source of truth shared with the macOS tests
/// (Tests/macos/main.swift). The csproj copies it next to the test binary; otherwise it is found by
/// walking up from the binary / working directory to the repo root. GMB_PROTOCOL_SPEC overrides.
/// A missing spec fails every test here loudly.
/// </summary>
public static class EdgeRelaySpecFile
{
    static readonly Lazy<JsonDocument> Doc = new(Load);

    public static JsonElement Root => Doc.Value.RootElement;

    public static string Path { get; private set; } = "";

    static JsonDocument Load()
    {
        var candidates = new List<string>();
        string? env = Environment.GetEnvironmentVariable("GMB_PROTOCOL_SPEC");
        if (!string.IsNullOrEmpty(env)) candidates.Add(env);
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            DirectoryInfo? dir = new DirectoryInfo(start);
            for (int i = 0; i < 16 && dir != null; i++, dir = dir.Parent)
                candidates.Add(System.IO.Path.Combine(dir.FullName, "protocol", "edge-relay.json"));
        }
        foreach (var c in candidates)
        {
            if (!File.Exists(c)) continue;
            Path = c;
            return JsonDocument.Parse(File.ReadAllText(c));
        }
        throw new FileNotFoundException("protocol/edge-relay.json not found (looked in: " + string.Join("; ", candidates) + "). Set GMB_PROTOCOL_SPEC.");
    }

    public static JsonElement At(string path)
    {
        var e = Root;
        foreach (var key in path.Split('.'))
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out var next))
                throw new InvalidDataException("protocol/edge-relay.json has no " + path);
            e = next;
        }
        return e;
    }

    public static double Num(string path) => At(path).GetDouble();
    public static int Int(string path) => At(path).GetInt32();
    public static string[] Strings(string path) => At(path).EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
    public static IEnumerable<JsonElement> Items(string path) => At(path).EnumerateArray();
}

public class EdgeRelaySpecConstantTests
{
    [Fact]
    public void SpecFile_IsFoundAndParses()
    {
        Assert.Equal("GamepadMouseBar Edge Relay", EdgeRelaySpecFile.At("name").GetString());
        Assert.True(File.Exists(EdgeRelaySpecFile.Path));
    }

    [Fact]
    public void WireConstants_MatchTheCode()
    {
        Assert.Equal(EdgeRelaySpec.WireVersion, EdgeRelaySpecFile.Int("wire_version"));
        Assert.Equal(EdgeRelaySpec.ProtocolLevel, EdgeRelaySpecFile.Int("protocol_level"));
        Assert.Equal(EdgeRelayConfig.DefaultPort, EdgeRelaySpecFile.Int("port"));
        Assert.Equal(EdgeRelaySpec.MaxPacketBytes, EdgeRelaySpecFile.Int("wire_format.max_packet_bytes"));
        Assert.Equal(EdgeRelayReplayWindow.DefaultMaxAgeSeconds, EdgeRelaySpecFile.Num("security.timestamp_window_seconds"));
        Assert.Equal(EdgeRelayReplayWindow.Capacity, EdgeRelaySpecFile.Int("security.replay_window_entries"));
        Assert.Equal(EdgeRelayMsgIdDedup.Capacity, EdgeRelaySpecFile.Int("security.msg_id_dedup_capacity"));
        Assert.Equal(EdgeRelayCodec.MaxTextBytes, EdgeRelaySpecFile.Int("text.max_text_bytes"));
        Assert.Equal(EdgeRelaySpec.MaxTextBytesAccepted, EdgeRelaySpecFile.Int("text.max_text_bytes_accepted"));
        Assert.Equal(EdgeRelayCodec.MaxStatusChars, EdgeRelaySpecFile.Int("text.max_status_chars"));
        Assert.Equal(EdgeRelayTestVector.Secret, EdgeRelaySpecFile.At("secret_for_vectors").GetString());
    }

    [Fact]
    public void VoiceTimeouts_AgreeWithTheMac()
    {
        // PR #24: sessions no longer end on silence and are capped at 10 minutes, far longer than the
        // pill's safety timeout, so the Mac keeps the pill alive with a listening keepalive instead.
        double macUpper = EdgeRelaySpecFile.Num("timeouts.voice_max_duration_seconds") + EdgeRelaySpecFile.Num("timeouts.voice_finishing_safety_seconds");
        Assert.Equal(EdgeRelaySpecFile.Num("timeouts.mac_voice_session_upper_bound_seconds"), macUpper);
        Assert.Equal(EdgeRelaySpec.VoiceMaxDurationSeconds, EdgeRelaySpecFile.Num("timeouts.voice_max_duration_seconds"));
        Assert.Equal(600.0, EdgeRelaySpec.VoiceMaxDurationSeconds);
        Assert.False(EdgeRelaySpecFile.At("timeouts.voice_auto_stop_on_silence").GetBoolean(), "never stop on silence");
        Assert.Equal(VoiceRelayHud.ListeningSafetyMs, EdgeRelaySpecFile.Num("timeouts.pc_listening_hud_safety_seconds") * 1000);
        Assert.Equal(EdgeRelaySpec.PcVoiceDownSafetySeconds, EdgeRelaySpecFile.Num("timeouts.pc_voice_down_safety_seconds"));
        Assert.Equal(EdgeRelaySpec.VoiceKeepaliveIntervalSeconds, EdgeRelaySpecFile.Num("timeouts.voice_keepalive_interval_seconds"));
        Assert.True(3 * EdgeRelaySpec.VoiceKeepaliveIntervalSeconds <= VoiceRelayHud.ListeningSafetyMs / 1000.0,
            "two lost keepalives in a row never hide the listening pill");
        Assert.True(VoiceRelayHud.ListeningSafetyMs / 1000.0 < EdgeRelaySpec.PcVoiceDownSafetySeconds);
    }

    [Fact]
    public void VoiceHaptics_MatchTheSharedTable()
    {
        static string Name(FeedbackIntent i) => i switch
        {
            FeedbackIntent.VoiceOn => "voiceOn",
            FeedbackIntent.VoiceOff => "voiceOff",
            _ => i.ToString(),
        };
        foreach (var (key, cue) in new[] { ("start", RemoteVoiceCue.Start), ("done", RemoteVoiceCue.Done), ("error", RemoteVoiceCue.Error) })
        {
            var spec = EdgeRelaySpecFile.Items("voice_haptics." + key).ToList();
            var ours = VoiceHapticPatterns.For(cue);
            Assert.Equal(spec.Count, ours.Count);
            for (int i = 0; i < spec.Count; i++)
            {
                var pulse = spec[i].EnumerateArray().ToList();
                Assert.Equal(pulse[0].GetString(), Name(ours[i].Intent));
                Assert.Equal(pulse[1].GetDouble(), ours[i].Offset, 9);
            }
        }
    }

    [Fact]
    public void HeartbeatAndRemoteConstants_MatchTheCode()
    {
        Assert.Equal(EdgeRelaySpec.PingIntervalSeconds, EdgeRelaySpecFile.Num("heartbeat.ping_interval_seconds"));
        Assert.Equal(EdgeRelaySpec.NoResponseAfterSeconds, EdgeRelaySpecFile.Num("heartbeat.no_response_after_seconds"));
        Assert.Equal(EdgeRelaySpec.ControllersZeroAlertAfterSeconds, EdgeRelaySpecFile.Num("heartbeat.controllers_zero_alert_after_seconds"));
        Assert.Equal(EdgeRelaySpec.RemoteKeepaliveSeconds, EdgeRelaySpecFile.Num("remote.keepalive_interval_seconds"));
        Assert.Equal(EdgeRelaySpec.RemoteButtonReleaseTimeoutSeconds, EdgeRelaySpecFile.Num("remote.button_release_timeout_seconds"));
        Assert.Equal(EdgeRelaySpec.RemoteSessionTimeoutSeconds, EdgeRelaySpecFile.Num("remote.session_timeout_seconds"));
        Assert.Equal(EdgeRelaySpec.MaxMoveDelta, EdgeRelaySpecFile.Int("remote.max_move_delta"));
        Assert.Equal(EdgeRelaySpec.MaxScrollDelta, EdgeRelaySpecFile.Int("remote.max_scroll_delta"));
        Assert.Equal(EdgeRelaySpecFile.Strings("remote.keys_allowed"), EdgeRelayRemoteKeys.Allowed.ToArray());
        foreach (var k in EdgeRelayRemoteKeys.Allowed) Assert.True(EdgeRelayRemoteKeys.IsAllowed(k), k);
        foreach (var k in EdgeRelaySpecFile.Strings("remote.keys_rejected_examples")) Assert.False(EdgeRelayRemoteKeys.IsAllowed(k), "'" + k + "'");
        Assert.Equal(new[] { "left", "right", "middle" }, EdgeRelaySpecFile.Strings("remote.buttons_allowed"));
        foreach (var b in EdgeRelaySpecFile.Strings("remote.buttons_allowed")) Assert.NotNull(RemoteButtons.Parse(b));
        foreach (var rate in EdgeRelaySpecFile.At("remote.rate_limit_per_second").EnumerateObject())
        {
            var t = EdgeRelayCodec.StringToType(rate.Name);
            Assert.NotNull(t);
            Assert.Equal(EdgeRelaySpec.RemoteRatePerSecond[t!.Value], rate.Value.GetDouble());
        }
        Assert.Equal(5, EdgeRelaySpec.RemoteRatePerSecond.Count);
    }

    [Fact]
    public void MessageTypes_AreTheSameTableOnBothSides()
    {
        var messages = EdgeRelaySpecFile.Items("messages").ToList();
        var wire = messages.Select(m => m.GetProperty("type").GetString()!).ToList();
        Assert.Equal(15, wire.Count);
        Assert.Equal(wire.OrderBy(x => x, StringComparer.Ordinal), EdgeRelayCodec.WireTypes.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(Enum.GetValues<EdgeRelayPacketType>().Length, EdgeRelayCodec.WireTypes.Count);
        foreach (var m in messages)
        {
            string name = m.GetProperty("type").GetString()!;
            var t = EdgeRelayCodec.StringToType(name);
            Assert.NotNull(t);
            Assert.Equal(name, EdgeRelayCodec.TypeToString(t!.Value));
            bool requiresNothing = !m.GetProperty("required").EnumerateArray().Any();
            var bare = new EdgeRelayPacket { Type = t.Value, Timestamp = 1, Sequence = 1 };
            // fn_slot never required its slot on decode (v1); everything else follows the table.
            bool expected = requiresNothing || t == EdgeRelayPacketType.FnSlot;
            Assert.True(expected == EdgeRelayCodec.HasRequiredFields(bare), name);
        }
    }
}

public class EdgeRelaySpecVectorTests
{
    public static IEnumerable<object[]> VectorNames() =>
        EdgeRelaySpecFile.Items("vectors").Select(v => new object[] { v.GetProperty("name").GetString()! });

    static JsonElement Vector(string name) => EdgeRelaySpecFile.Items("vectors").First(v => v.GetProperty("name").GetString() == name);

    [Theory]
    [MemberData(nameof(VectorNames))]
    public void Vector_EncodesSignsAndRoundTrips(string name)
    {
        var v = Vector(name);
        string canonical = v.GetProperty("canonical_json").GetString()!;
        string mac = v.GetProperty("hmac").GetString()!;
        string secret = EdgeRelaySpecFile.At("secret_for_vectors").GetString()!;

        var fromFields = EdgeRelayCodec.Decode(v.GetProperty("fields"));
        Assert.NotNull(fromFields);
        Assert.Equal(canonical, EdgeRelayCodec.CanonicalJson(fromFields!));
        Assert.Equal(mac, EdgeRelayHmac.Compute(canonical, secret));
        Assert.True(EdgeRelayHmac.Verify(canonical, mac, secret));
        Assert.False(EdgeRelayHmac.Verify(canonical, mac, secret + "x"));

        var decoded = EdgeRelayCodec.Decode(canonical);
        Assert.NotNull(decoded);
        Assert.Equal(canonical, EdgeRelayCodec.CanonicalJson(decoded!));
        byte[] wire = EdgeRelayCodec.Encode(decoded!, mac);
        var split = EdgeRelayCodec.Split(wire, wire.Length);
        Assert.NotNull(split);
        Assert.Equal(canonical, split!.Value.Json);
        Assert.Equal(mac, split.Value.Hmac);
        Assert.True(wire.Length <= EdgeRelaySpec.MaxPacketBytes);
    }

    [Fact]
    public void Vectors_CoverEveryNewPacketType()
    {
        var names = VectorNames().Select(o => (string)o[0]).ToList();
        foreach (var n in new[] { "fn_slot", "type_text_zh", "voice_status_done", "ping_v2", "pong_legacy", "pc_status", "type_text_ack",
                                  "remote_mode_on", "remote_move", "remote_click", "remote_scroll", "remote_key" })
            Assert.Contains(n, names);
    }

    [Fact]
    public void LegacyHardCodedVectors_AreTheSpecVectors()
    {
        Assert.Equal(EdgeRelayTestVector.ExpectedCanonicalJson, Vector("fn_slot").GetProperty("canonical_json").GetString());
        Assert.Equal(EdgeRelayTestVector.ExpectedHmac, Vector("fn_slot").GetProperty("hmac").GetString());
        Assert.Equal(EdgeRelaySpeechTestVector.TypeTextCanonicalJson, Vector("type_text_zh").GetProperty("canonical_json").GetString());
        Assert.Equal(EdgeRelaySpeechTestVector.TypeTextHmac, Vector("type_text_zh").GetProperty("hmac").GetString());
        Assert.Equal(EdgeRelaySpeechTestVector.VoiceStatusCanonicalJson, Vector("voice_status_done").GetProperty("canonical_json").GetString());
        Assert.Equal(EdgeRelaySpeechTestVector.VoiceStatusHmac, Vector("voice_status_done").GetProperty("hmac").GetString());
        Assert.Equal(EdgeRelaySpeechTestVector.TypeTextText, EdgeRelayCodec.Decode(EdgeRelaySpeechTestVector.TypeTextCanonicalJson)!.Text);
    }

    [Fact]
    public void DecodeCases_UnknownTypesIgnored_WrongTypedOptionalsTolerated()
    {
        foreach (var c in EdgeRelaySpecFile.Items("decode_cases"))
        {
            string name = c.GetProperty("name").GetString()!;
            var d = EdgeRelayCodec.Decode(c.GetProperty("json").GetString()!);
            bool valid = c.GetProperty("valid").GetBoolean();
            Assert.True((d != null) == valid, name);
            if (valid && c.TryGetProperty("type", out var t)) Assert.Equal(t.GetString(), EdgeRelayCodec.TypeToString(d!.Type));
        }
        // P2-2 item 3: a non-string optional field no longer throws away the whole packet.
        var tolerant = EdgeRelayCodec.Decode("{\"sender\":7,\"seq\":1,\"slot\":5,\"ts\":1.000,\"type\":\"toggle_mode\",\"v\":1}");
        Assert.NotNull(tolerant);
        Assert.Null(tolerant!.Slot);
        Assert.Null(tolerant.Sender);
        Assert.Null(EdgeRelayCodec.Decode("{\"controllers\":true,\"mouse_mode\":1,\"seq\":1,\"service_state\":\"ok\",\"ts\":1.000,\"type\":\"pc_status\",\"v\":1,\"version\":\"x\"}"));
        Assert.Null(EdgeRelayCodec.Decode("[1,2]"));
    }

    [Fact]
    public void PcStatusBuilder_ProducesTheSpecVectors()
    {
        var zero = EdgeRelayPcStatus.Build(new PcHealth(0, true, InputServiceHealth.Synced, "2.0.1", 1167), 100, false, "JACKPC", 7, 1735500001.012);
        Assert.Equal(Vector("pc_status").GetProperty("canonical_json").GetString(), EdgeRelayCodec.CanonicalJson(zero));
        // hid_err only explains something while no controller is present.
        var ok = EdgeRelayPcStatus.Build(new PcHealth(1, false, InputServiceHealth.NotInstalled, "2.0.1", 1167), 101, false, "JACKPC", 8, 1735500003.000);
        Assert.Equal(Vector("pc_status_ok").GetProperty("canonical_json").GetString(), EdgeRelayCodec.CanonicalJson(ok));
        var ack = EdgeRelayPcStatus.Ack("a1b2c3-0", "accepted", "JACKPC", 9, 1735500000.300);
        Assert.Equal(Vector("type_text_ack").GetProperty("canonical_json").GetString(), EdgeRelayCodec.CanonicalJson(ack));
    }

    [Theory]
    [InlineData(InputServiceHealth.Synced, "ok")]
    [InlineData(InputServiceHealth.Running, "ok")]
    [InlineData(InputServiceHealth.NotInstalled, "not_installed")]
    [InlineData(InputServiceHealth.OutOfDate, "degraded")]
    [InlineData(InputServiceHealth.Incompatible, "degraded")]
    [InlineData(InputServiceHealth.NotResponding, "degraded")]
    [InlineData(InputServiceHealth.Stopped, "degraded")]
    [InlineData(InputServiceHealth.Unknown, "degraded")]
    public void ServiceState_Mapping(InputServiceHealth h, string wire) => Assert.Equal(wire, EdgeRelayPcStatus.ServiceState(h));

    [Fact]
    public void PcStatus_EmptyVersionAndNegativeCountAreSanitized()
    {
        var p = EdgeRelayPcStatus.Build(new PcHealth(-3, false, InputServiceHealth.Synced, "", 0), 1, false, "PC", 1, 1);
        Assert.Equal(0, p.Controllers);
        Assert.Equal("unknown", p.AppVersion);
        Assert.Null(p.HidError);
        Assert.NotNull(EdgeRelayCodec.Decode(EdgeRelayCodec.CanonicalJson(p)));
    }
}

public class EmergencyInputGateTests
{
    const string Mac = "mac-mini#1a2b";

    static EdgeRelayPacket Move(int dx, int dy, string sender = Mac) => new() { Type = EdgeRelayPacketType.RemoteMove, Dx = dx, Dy = dy, Sender = sender, Timestamp = 1, Sequence = 1 };
    static EdgeRelayPacket Scroll(int dx, int dy) => new() { Type = EdgeRelayPacketType.RemoteScroll, Dx = dx, Dy = dy, Sender = Mac, Timestamp = 1, Sequence = 1 };
    static EdgeRelayPacket Click(string button, bool down) => new() { Type = EdgeRelayPacketType.RemoteClick, Button = button, Down = down, Sender = Mac, Timestamp = 1, Sequence = 1 };
    static EdgeRelayPacket Key(string? key) => new() { Type = EdgeRelayPacketType.RemoteKey, Key = key, Sender = Mac, Timestamp = 1, Sequence = 1 };

    static EmergencyInputGate Enabled(double now = 0)
    {
        var g = new EmergencyInputGate();
        var a = g.OnMode(Mac, true, 0, now);
        Assert.True(a.Started);
        return g;
    }

    [Fact]
    public void NoSession_RejectsEverything()
    {
        var g = new EmergencyInputGate();
        var a = new RemoteActions();
        Assert.Equal(RemoteVerdict.RejectNotEnabled, g.OnInput(Move(5, 5), 0, 0, a));
        Assert.True(a.IsEmpty);
    }

    [Fact]
    public void SessionAndZeroControllers_Accepts_AndClamps()
    {
        var g = Enabled();
        var a = new RemoteActions();
        Assert.Equal(RemoteVerdict.Accept, g.OnInput(Move(99999, -99999), 0, 0.1, a));
        Assert.Equal(EdgeRelaySpec.MaxMoveDelta, a.MoveDx);
        Assert.Equal(-EdgeRelaySpec.MaxMoveDelta, a.MoveDy);
        var w = new RemoteActions();
        Assert.Equal(RemoteVerdict.Accept, g.OnInput(Scroll(-99999, 240), 0, 0.2, w));
        Assert.Equal(-EdgeRelaySpec.MaxScrollDelta, w.WheelDx);
        Assert.Equal(240, w.WheelDy);
    }

    [Fact]
    public void ControllerPresent_RejectsAndEndsTheSession_EvenIfExplicitlyEnabled()
    {
        var g = Enabled();
        var down = new RemoteActions();
        Assert.Equal(RemoteVerdict.Accept, g.OnInput(Click("left", true), 0, 0.1, down));
        var a = new RemoteActions();
        Assert.Equal(RemoteVerdict.RejectControllerPresent, g.OnInput(Move(5, 5), 1, 0.2, a));
        Assert.Contains((RemoteButton.Left, false), a.Buttons);
        Assert.True(a.Ended);
        Assert.False(g.SessionActive(0.2));
        // Enabling while a controller is present is refused outright.
        var r = g.OnMode(Mac, true, 2, 0.3);
        Assert.True(r.Refused);
        Assert.False(g.SessionActive(0.3));
        Assert.Equal(RemoteVerdict.RejectControllerPresent, g.OnInput(Move(1, 1), 2, 0.4, new RemoteActions()));
    }

    [Fact]
    public void OtherSender_IsRejected()
    {
        var g = Enabled();
        Assert.Equal(RemoteVerdict.RejectNotEnabled, g.OnInput(Move(1, 1, "intruder#1"), 0, 0.1, new RemoteActions()));
        Assert.Equal(RemoteVerdict.Accept, g.OnInput(Move(1, 1), 0, 0.1, new RemoteActions()));
    }

    [Theory]
    [InlineData("escape", new ushort[] { 0x1B })]
    [InlineData("enter", new ushort[] { 0x0D })]
    [InlineData("tab", new ushort[] { 0x09 })]
    [InlineData("win", new ushort[] { 0x5B })]
    [InlineData("alt_tab", new ushort[] { 0x12, 0x09 })]
    public void AllowlistedKeys_MapToFixedChords(string key, ushort[] chord)
    {
        var g = Enabled();
        var a = new RemoteActions();
        Assert.Equal(RemoteVerdict.Accept, g.OnInput(Key(key), 0, 0.1, a));
        Assert.Equal(chord, a.KeyChord);
    }

    [Theory]
    [InlineData("f4")]
    [InlineData("alt_f4")]
    [InlineData("ctrl_alt_del")]
    [InlineData("Escape")]
    [InlineData("delete")]
    [InlineData("a")]
    [InlineData("")]
    [InlineData(null)]
    public void OtherKeys_AreRejected(string? key)
    {
        var g = Enabled();
        var a = new RemoteActions();
        Assert.Equal(RemoteVerdict.RejectKeyNotAllowed, g.OnInput(Key(key), 0, 0.1, a));
        Assert.Null(a.KeyChord);
    }

    [Fact]
    public void BadButton_IsRejected_AndClicksAreIdempotent()
    {
        var g = Enabled();
        Assert.Equal(RemoteVerdict.RejectBadButton, g.OnInput(Click("x1", true), 0, 0.1, new RemoteActions()));
        var a = new RemoteActions();
        g.OnInput(Click("middle", true), 0, 0.1, a);
        Assert.Equal((RemoteButton.Middle, true), Assert.Single(a.Buttons));
        var again = new RemoteActions();
        g.OnInput(Click("middle", true), 0, 0.2, again);
        Assert.Empty(again.Buttons);
        var upStray = new RemoteActions();
        g.OnInput(Click("right", false), 0, 0.3, upStray);
        Assert.Empty(upStray.Buttons);   // keepalive re-asserts of "up" inject nothing
    }

    [Fact]
    public void HeldButtons_ReleasedAfterTwoSecondsWithoutPackets()
    {
        var g = Enabled();
        g.OnInput(Click("left", true), 0, 1.0, new RemoteActions());
        Assert.Empty(g.Tick(0, 2.9).Buttons);
        var a = g.Tick(0, 3.1);
        Assert.Equal((RemoteButton.Left, false), Assert.Single(a.Buttons));
        Assert.Empty(g.ButtonsDown);
        Assert.True(g.SessionActive(3.1), "the session itself lives on (keepalives)");
    }

    [Fact]
    public void Session_EndsAfterTenSecondsWithoutPackets_AndOnModeOff()
    {
        var g = Enabled();
        Assert.True(g.SessionActive(9.9));
        var a = g.Tick(0, 10.5);
        Assert.True(a.Ended);
        Assert.False(g.SessionActive(10.5));
        Assert.Equal(RemoteVerdict.RejectNotEnabled, g.OnInput(Move(1, 1), 0, 10.6, new RemoteActions()));

        var h = Enabled();
        h.OnInput(Click("right", true), 0, 0.1, new RemoteActions());
        var off = h.OnMode(Mac, false, 0, 0.2);
        Assert.True(off.Ended);
        Assert.Equal((RemoteButton.Right, false), Assert.Single(off.Buttons));
        Assert.Equal(RemoteVerdict.RejectNotEnabled, h.OnInput(Move(1, 1), 0, 0.3, new RemoteActions()));
        Assert.False(h.OnMode("someone-else", false, 0, 0.4).Ended, "another sender cannot end it");
    }

    [Fact]
    public void ControllerComingBack_ReleasesEverythingOnTheNextTick()
    {
        var g = Enabled();
        g.OnInput(Click("left", true), 0, 0.1, new RemoteActions());
        g.OnInput(Click("middle", true), 0, 0.1, new RemoteActions());
        var a = g.Tick(1, 0.2);
        Assert.True(a.Ended);
        Assert.Contains((RemoteButton.Left, false), a.Buttons);
        Assert.Contains((RemoteButton.Middle, false), a.Buttons);
        Assert.False(g.SessionActive(0.2));
        Assert.True(g.Tick(1, 0.3).IsEmpty);
    }

    [Fact]
    public void KeepaliveRefreshesTheSession_AndReleaseAndEndCleansUp()
    {
        var g = Enabled();
        for (double t = 0.5; t < 30; t += 0.5) Assert.False(g.OnMode(Mac, true, 0, t).Started);
        Assert.True(g.SessionActive(30));
        g.OnInput(Click("left", true), 0, 30, new RemoteActions());
        var end = g.ReleaseAndEnd();
        Assert.Equal((RemoteButton.Left, false), Assert.Single(end.Buttons));
        Assert.False(g.SessionActive(30));
        Assert.True(g.OnMode(Mac, true, 0, 30.5).Started, "a keepalive after a reset re-opens it");
    }

    [Fact]
    public void RateLimiter_PerType_RefillsOverTime()
    {
        var r = new EdgeRelayRateLimiter();
        int ok = 0;
        for (int i = 0; i < 20; i++) if (r.TryAcquire(EdgeRelayPacketType.RemoteKey, 0)) ok++;
        Assert.Equal(5, ok);   // burst of max(5, 10 / 4)
        Assert.False(r.TryAcquire(EdgeRelayPacketType.RemoteKey, 0.05));
        Assert.True(r.TryAcquire(EdgeRelayPacketType.RemoteKey, 0.2));
        // Moves are independent and allow a much higher rate.
        int moves = 0;
        for (int i = 0; i < 100; i++) if (r.TryAcquire(EdgeRelayPacketType.RemoteMove, i * 0.01)) moves++;
        Assert.Equal(100, moves);
        int flood = 0;
        for (int i = 0; i < 1000; i++) if (r.TryAcquire(EdgeRelayPacketType.RemoteMove, 1.0)) flood++;
        Assert.True(flood <= 63, flood.ToString());
        // Types without a limit (legacy relay messages) are never limited here.
        for (int i = 0; i < 100; i++) Assert.True(r.TryAcquire(EdgeRelayPacketType.TypeText, 0));
        // A clock going backwards never locks a bucket for good.
        Assert.True(r.TryAcquire(EdgeRelayPacketType.RemoteClick, -100) || r.TryAcquire(EdgeRelayPacketType.RemoteClick, 0));
    }
}

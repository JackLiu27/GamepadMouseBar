using System.Text;
using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>Mac speech relay: type_text / voice_status protocol, dedup, Unicode input records, HUD mapping.</summary>
public class EdgeRelaySpeechProtocolTests
{
    [Fact]
    public void LegacyVectorUnchanged()
    {
        Assert.Equal(EdgeRelayTestVector.ExpectedCanonicalJson, EdgeRelayCodec.CanonicalJson(EdgeRelayTestVector.Packet));
        Assert.Equal(EdgeRelayTestVector.ExpectedHmac,
            EdgeRelayHmac.Compute(EdgeRelayTestVector.ExpectedCanonicalJson, EdgeRelayTestVector.Secret));
    }

    [Theory]
    [InlineData(EdgeRelayPacketType.VoiceDown, "{\"sender\":\"m\",\"seq\":7,\"ts\":1000.500,\"type\":\"voice_down\",\"v\":1}")]
    [InlineData(EdgeRelayPacketType.VoiceUp, "{\"sender\":\"m\",\"seq\":7,\"ts\":1000.500,\"type\":\"voice_up\",\"v\":1}")]
    [InlineData(EdgeRelayPacketType.ToggleMode, "{\"sender\":\"m\",\"seq\":7,\"ts\":1000.500,\"type\":\"toggle_mode\",\"v\":1}")]
    [InlineData(EdgeRelayPacketType.Ping, "{\"sender\":\"m\",\"seq\":7,\"ts\":1000.500,\"type\":\"ping\",\"v\":1}")]
    [InlineData(EdgeRelayPacketType.Pong, "{\"sender\":\"m\",\"seq\":7,\"ts\":1000.500,\"type\":\"pong\",\"v\":1}")]
    public void LegacyPacketsEncodeExactlyAsBefore(EdgeRelayPacketType type, string expected)
    {
        var p = new EdgeRelayPacket { Type = type, Timestamp = 1000.5, Sequence = 7, Sender = "m" };
        Assert.Equal(expected, EdgeRelayCodec.CanonicalJson(p));
        var d = EdgeRelayCodec.Decode(expected)!;
        Assert.Equal(type, d.Type);
        Assert.Null(d.Text);
        Assert.Null(d.MsgId);
        Assert.Null(d.State);
    }

    [Fact]
    public void TypeTextVector_CanonicalJsonAndHmac()
    {
        string json = EdgeRelayCodec.CanonicalJson(EdgeRelaySpeechTestVector.TypeText);
        Assert.Equal(EdgeRelaySpeechTestVector.TypeTextCanonicalJson, json);
        Assert.Equal(EdgeRelaySpeechTestVector.TypeTextHmac, EdgeRelayHmac.Compute(json, EdgeRelaySpeechTestVector.Secret));
    }

    [Fact]
    public void VoiceStatusVector_CanonicalJsonAndHmac()
    {
        string json = EdgeRelayCodec.CanonicalJson(EdgeRelaySpeechTestVector.VoiceStatus);
        Assert.Equal(EdgeRelaySpeechTestVector.VoiceStatusCanonicalJson, json);
        Assert.Equal(EdgeRelaySpeechTestVector.VoiceStatusHmac, EdgeRelayHmac.Compute(json, EdgeRelaySpeechTestVector.Secret));
    }

    [Fact]
    public void TypeTextVector_WireRoundTripVerifiesAndDecodes()
    {
        var p = EdgeRelaySpeechTestVector.TypeText;
        byte[] wire = EdgeRelayCodec.Encode(p, EdgeRelaySpeechTestVector.TypeTextHmac);
        var split = EdgeRelayCodec.Split(wire, wire.Length)!.Value;
        Assert.True(EdgeRelayHmac.Verify(split.Json, split.Hmac, EdgeRelaySpeechTestVector.Secret));
        var d = EdgeRelayCodec.Decode(split.Json)!;
        Assert.Equal(EdgeRelayPacketType.TypeText, d.Type);
        Assert.Equal(EdgeRelaySpeechTestVector.TypeTextText, d.Text);
        Assert.Equal("a1b2c3-0", d.MsgId);
        Assert.Equal(43UL, d.Sequence);
        Assert.Equal("mac-mini", d.Sender);
    }

    [Fact]
    public void VoiceStatus_DecodesAllFields()
    {
        var d = EdgeRelayCodec.Decode(EdgeRelaySpeechTestVector.VoiceStatusCanonicalJson)!;
        Assert.Equal(EdgeRelayPacketType.VoiceStatus, d.Type);
        Assert.Equal("done", d.State);
        Assert.Equal("已输入：你好", d.Preview);
        Assert.Null(d.Reason);

        var err = new EdgeRelayPacket { Type = EdgeRelayPacketType.VoiceStatus, State = "error", Reason = "请在 Mac 授权麦克风与语音识别", Timestamp = 1, Sequence = 2 };
        string json = EdgeRelayCodec.CanonicalJson(err);
        Assert.Equal("{\"reason\":\"请在 Mac 授权麦克风与语音识别\",\"seq\":2,\"state\":\"error\",\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}", json);
        Assert.Equal("请在 Mac 授权麦克风与语音识别", EdgeRelayCodec.Decode(json)!.Reason);
    }

    [Fact]
    public void Decode_RejectsIncompleteSpeechPackets()
    {
        Assert.Null(EdgeRelayCodec.Decode("{\"seq\":1,\"text\":\"hi\",\"ts\":1.000,\"type\":\"type_text\",\"v\":1}"));
        Assert.Null(EdgeRelayCodec.Decode("{\"msg_id\":\"x\",\"seq\":1,\"ts\":1.000,\"type\":\"type_text\",\"v\":1}"));
        Assert.Null(EdgeRelayCodec.Decode("{\"msg_id\":\"\",\"seq\":1,\"text\":\"hi\",\"ts\":1.000,\"type\":\"type_text\",\"v\":1}"));
        Assert.Null(EdgeRelayCodec.Decode("{\"seq\":1,\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}"));
        Assert.Null(EdgeRelayCodec.Decode("{\"msg_id\":5,\"seq\":1,\"text\":\"hi\",\"ts\":1.000,\"type\":\"type_text\",\"v\":1}"));
    }

    [Theory]
    [InlineData("a\"b", "a\\\"b")]
    [InlineData("a\\b", "a\\\\b")]
    [InlineData("l1\nl2\r\n", "l1\\nl2\\r\\n")]
    [InlineData("t\tt", "t\\tt")]
    [InlineData("\u0000\u0001\u001f", "\\u0000\\u0001\\u001f")]
    [InlineData("\b\f", "\\u0008\\u000c")]
    [InlineData("中文，标点。😀 / ok", "中文，标点。😀 / ok")]
    public void EscapeJson_EscapesEveryControlCharacter(string raw, string escaped)
    {
        Assert.Equal(escaped, EdgeRelayCodec.EscapeJson(raw));
        // Every escaped form is valid JSON that decodes back to the original text.
        var p = new EdgeRelayPacket { Type = EdgeRelayPacketType.TypeText, Text = raw, MsgId = "m", Timestamp = 1, Sequence = 1 };
        Assert.Equal(raw, EdgeRelayCodec.Decode(EdgeRelayCodec.CanonicalJson(p))!.Text);
    }

    [Fact]
    public void ChineseRoundTripThroughWire()
    {
        string text = "今天天气不错，我们去公园吧！（真的？）……“好的”";
        var p = new EdgeRelayPacket { Type = EdgeRelayPacketType.TypeText, Text = text, MsgId = "id-1", Timestamp = 1735500000.25, Sequence = 9, Sender = "s" };
        string json = EdgeRelayCodec.CanonicalJson(p);
        string hmac = EdgeRelayHmac.Compute(json, "k");
        byte[] wire = EdgeRelayCodec.Encode(p, hmac);
        var split = EdgeRelayCodec.Split(wire, wire.Length)!.Value;
        Assert.True(EdgeRelayHmac.Verify(split.Json, split.Hmac, "k"));
        Assert.Equal(text, EdgeRelayCodec.Decode(split.Json)!.Text);
    }

    [Fact]
    public void Retransmit_PassesReplayWindowButIsDeduplicated()
    {
        var replay = new EdgeRelayReplayWindow();
        var dedup = new EdgeRelayMsgIdDedup();
        double now = 1735500000.0;
        int typed = 0;
        // Original + 2 retransmits, 40 ms apart: new seq, fresh ts, same msg_id.
        for (int copy = 0; copy < 3; copy++)
        {
            ulong seq = 100UL + (ulong)copy;
            double ts = now + copy * 0.04;
            Assert.Equal(EdgeRelayReplayWindow.Result.Ok, replay.Check("mac", ts, seq, ts));
            if (dedup.TryAccept("mac", "abc-0")) typed++;
        }
        Assert.Equal(1, typed);
        // Next chunk (own msg_id) is typed.
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, replay.Check("mac", now + 0.12, 103, now + 0.12));
        Assert.True(dedup.TryAccept("mac", "abc-1"));
        // A literal replay of an earlier datagram (same seq) never reaches the dedup.
        Assert.Equal(EdgeRelayReplayWindow.Result.SequenceReplay, replay.Check("mac", now, 101, now + 0.2));
    }

    [Fact]
    public void Dedup_RingKeepsLast64()
    {
        var d = new EdgeRelayMsgIdDedup();
        for (int i = 0; i < 64; i++) Assert.True(d.TryAccept("mac", "id" + i));
        Assert.Equal(64, d.Count);
        Assert.False(d.TryAccept("mac", "id0"));
        Assert.True(d.TryAccept("mac", "id64"));   // evicts id0
        Assert.Equal(64, d.Count);
        Assert.True(d.TryAccept("mac", "id0"));    // forgotten after 64 newer ids
        Assert.False(d.TryAccept("mac", "id64"));
        Assert.True(d.TryAccept("other", "id64"), "keyed per sender");
        Assert.False(d.TryAccept("mac", ""));
        Assert.False(d.TryAccept("mac", null));
    }

    [Fact]
    public void ChunkedText_EachChunkTypedOnceInOrder()
    {
        var dedup = new EdgeRelayMsgIdDedup();
        var typed = new List<string>();
        // The Mac sends chunk i three times before chunk i + 1.
        var wire = new List<(string Id, string Text)>();
        string[] chunks = { "第一段，", "第二段。", "第三段！" };
        for (int i = 0; i < chunks.Length; i++)
            for (int c = 0; c < 3; c++) wire.Add(("q7-" + i, chunks[i]));
        foreach (var (id, text) in wire)
            if (dedup.TryAccept("mac", id)) typed.Add(text);
        Assert.Equal(chunks, typed);
        // Losing the first copy of a chunk still types it once (a retransmit arrives).
        var d2 = new EdgeRelayMsgIdDedup();
        Assert.True(d2.TryAccept("mac", "z-0"));
        Assert.False(d2.TryAccept("mac", "z-0"));
    }
}

public class UnicodeTextInputTests
{
    const uint U = UnicodeTextInput.KEYEVENTF_UNICODE, Up = UnicodeTextInput.KEYEVENTF_KEYUP;

    static string Typed(InputRecord[] records)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < records.Length; i += 2)
        {
            Assert.Equal(InputKind.Keyboard, records[i].Kind);
            Assert.Equal((ushort)0, records[i].Vk);
            Assert.Equal(U, records[i].Flags);
            Assert.Equal(U | Up, records[i + 1].Flags);
            Assert.Equal(records[i].Scan, records[i + 1].Scan);
            Assert.Equal((ushort)0, records[i + 1].Vk);
            sb.Append((char)records[i].Scan);
        }
        return sb.ToString();
    }

    [Fact]
    public void Ascii_OneDownUpPairPerCharacter()
    {
        var r = UnicodeTextInput.BuildRecords("Hi!");
        Assert.Equal(6, r.Length);
        Assert.Equal(InputRecord.Key(0, 'H', U), r[0]);
        Assert.Equal(InputRecord.Key(0, 'H', U | Up), r[1]);
        Assert.Equal("Hi!", Typed(r));
    }

    [Fact]
    public void ChineseAndPunctuation()
    {
        string s = "你好，世界。「测试」？！";
        var r = UnicodeTextInput.BuildRecords(s);
        Assert.Equal(s.Length * 2, r.Length);
        Assert.Equal((ushort)'你', r[0].Scan);
        Assert.Equal((ushort)0xFF0C, r[4].Scan);   // ，
        Assert.Equal(s, Typed(r));
    }

    [Fact]
    public void SurrogatePair_SendsBothCodeUnits()
    {
        string s = "a😀b";
        var r = UnicodeTextInput.BuildRecords(s);
        Assert.Equal(8, r.Length);
        Assert.Equal((ushort)0xD83D, r[2].Scan);
        Assert.Equal((ushort)0xD83D, r[3].Scan);
        Assert.Equal((ushort)0xDE00, r[4].Scan);
        Assert.Equal(s, Typed(r));
    }

    [Theory]
    [InlineData("a\rb", "ab")]
    [InlineData("line1\nline2", "line1 line2")]
    [InlineData("line1\r\nline2", "line1 line2")]
    [InlineData("a \nb", "a b")]
    [InlineData("a\n b", "a b")]
    [InlineData("tab\there", "tab here")]
    [InlineData("\u0001\u0008x\u001b\u007f\u0085y", "xy")]
    [InlineData("中文\u0000。", "中文。")]
    [InlineData("😀", "😀")]
    [InlineData("", "")]
    public void Sanitize_DropsOrMapsControlCharacters(string raw, string clean)
    {
        Assert.Equal(clean, UnicodeTextInput.Sanitize(raw));
    }

    [Fact]
    public void Sanitize_DropsUnpairedSurrogates()
    {
        // Built in code: xUnit's InlineData serialization replaces lone surrogates.
        string raw = "bad" + (char)0xD800 + "surrogate" + (char)0xDC00 + "!" + (char)0xDE00 + (char)0xD83D;
        Assert.Equal("badsurrogate!", UnicodeTextInput.Sanitize(raw));
    }

    [Fact]
    public void Sanitize_NullIsEmpty() => Assert.Equal("", UnicodeTextInput.Sanitize(null));

    [Fact]
    public void Batches_AtMost64RecordsAndCoverEverything()
    {
        string s = new string('字', 100);
        var r = UnicodeTextInput.BuildRecords(s);
        var batches = UnicodeTextInput.Batches(r);
        Assert.All(batches, b => Assert.True(b.Count <= InputServiceProtocol.MaxBatch));
        Assert.All(batches, b => Assert.True(b.Count % 2 == 0, "a key-down never loses its key-up"));
        Assert.Equal(new[] { 64, 64, 64, 8 }, batches.Select(b => b.Count));
        Assert.Equal(r, batches.SelectMany(b => b).ToArray());
    }

    [Fact]
    public void Batches_NeverSplitASurrogatePair()
    {
        // 31 BMP chars (62 records) then an emoji (4 records): the emoji must start the next batch.
        string s = new string('a', 31) + "😀" + "b";
        var r = UnicodeTextInput.BuildRecords(s);
        var batches = UnicodeTextInput.Batches(r);
        Assert.Equal(new[] { 62, 6 }, batches.Select(b => b.Count));
        Assert.Equal((ushort)0xD83D, batches[1][0].Scan);
        Assert.Equal(r, batches.SelectMany(b => b).ToArray());
    }

    [Fact]
    public void Batches_EncodeAsValidServiceRequests()
    {
        var r = UnicodeTextInput.BuildRecords("你好😀 world，再见！" + new string('x', 70));
        uint seq = 1;
        foreach (var b in UnicodeTextInput.Batches(r))
        {
            byte[] frame = InputServiceProtocol.EncodeRequest(InputOp.SendInput, seq, b.ToArray());
            Assert.Equal(FrameError.None, InputServiceProtocol.TryParseRequest(frame, out var header, out var parsed));
            Assert.Equal(InputOp.SendInput, header.Op);
            Assert.Equal(b.ToArray(), parsed);
            seq++;
        }
    }

    [Fact]
    public void EmptyText_NoRecordsNoBatches()
    {
        Assert.Empty(UnicodeTextInput.BuildRecords(""));
        Assert.Empty(UnicodeTextInput.Batches(Array.Empty<InputRecord>()));
    }
}

public class VoiceRelayHudTests
{
    [Fact]
    public void Listening_IsPersistentWithSafetyTimeout()
    {
        var s = VoiceRelayHud.Map("listening", null, null)!.Value;
        Assert.Equal(VoiceHudStyle.Listening, s.Style);
        Assert.Equal("语音聆听中…", s.Title);
        Assert.True(s.Persistent);
        Assert.Equal(35_000, s.HoldMs);
    }

    [Fact]
    public void Processing_IsBrief()
    {
        var s = VoiceRelayHud.Map("processing", null, null)!.Value;
        Assert.Equal("识别中…", s.Title);
        Assert.False(s.Persistent);
        Assert.True(s.HoldMs <= 2000);
    }

    [Fact]
    public void Done_WithAndWithoutPreview()
    {
        Assert.Equal("已输入", VoiceRelayHud.Map("done", null, null)!.Value.Title);
        Assert.Equal("已输入：你好世界", VoiceRelayHud.Map("done", "你好世界", null)!.Value.Title);
        var longOne = VoiceRelayHud.Map("done", new string('长', 60), null)!.Value.Title;
        Assert.Equal("已输入：" + new string('长', VoiceRelayHud.MaxShownChars) + "…", longOne);
        Assert.Equal(VoiceHudStyle.Done, VoiceRelayHud.Map("done", "x", null)!.Value.Style);
    }

    [Fact]
    public void Error_ShowsReasonOrGenericText()
    {
        var s = VoiceRelayHud.Map("error", null, "请在 Mac 授权麦克风与语音识别")!.Value;
        Assert.Equal(VoiceHudStyle.Error, s.Style);
        Assert.Equal("请在 Mac 授权麦克风与语音识别", s.Title);
        Assert.Equal("语音输入失败", VoiceRelayHud.Map("error", null, "  ")!.Value.Title);
    }

    [Fact]
    public void UnknownState_ShowsNothing()
    {
        Assert.Null(VoiceRelayHud.Map("exploded", null, null));
        Assert.Null(VoiceRelayHud.Map(null, null, null));
    }

    [Fact]
    public void Shorten_KeepsEmojiWhole()
    {
        string s = new string('a', VoiceRelayHud.MaxShownChars - 1) + "😀😀";
        Assert.Equal(new string('a', VoiceRelayHud.MaxShownChars - 1) + "😀…", VoiceRelayHud.Shorten(s));
        Assert.Equal("a b", VoiceRelayHud.Shorten(" a\nb "));
    }
}

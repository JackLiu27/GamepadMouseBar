using System.Text;
using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>
/// Remote dictation live caption (protocol level 3): voice_status partial + session on the wire,
/// the PC session tracker (late / out-of-order / lost packets), the HUD mapping and the caption
/// line breaking. Same vectors and rules as Tests/macos/main.swift (protocol/edge-relay.json).
/// </summary>
public class LiveCaptionProtocolTests
{
    [Fact]
    public void SpecConstants_MatchTheCode()
    {
        Assert.Equal(3, EdgeRelaySpec.ProtocolLevel);
        Assert.Equal(EdgeRelayCodec.MaxLivePreviewBytes, EdgeRelaySpecFile.Int("text.max_live_preview_bytes"));
        Assert.Equal(EdgeRelayCodec.LivePreviewMinIntervalSeconds, EdgeRelaySpecFile.Num("text.live_preview_min_interval_seconds"));
        Assert.True(1.0 / EdgeRelayCodec.LivePreviewMinIntervalSeconds <= 8, "at most ~8 updates per second");
        Assert.Contains("session", EdgeRelaySpecFile.Items("messages")
            .First(m => m.GetProperty("type").GetString() == "voice_status").GetProperty("optional").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("partial", EdgeRelaySpecFile.At("fields.state").GetString());
    }

    [Fact]
    public void SessionField_KeyOrderAndRoundTrip()
    {
        var p = new EdgeRelayPacket { Type = EdgeRelayPacketType.VoiceStatus, Timestamp = 1, Sequence = 2, Sender = "m", State = "partial", Preview = "你好", Session = 7 };
        string json = EdgeRelayCodec.CanonicalJson(p);
        Assert.Equal("{\"preview\":\"你好\",\"sender\":\"m\",\"seq\":2,\"session\":7,\"state\":\"partial\",\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}", json);
        var d = EdgeRelayCodec.Decode(json)!;
        Assert.Equal(7, d.Session);
        Assert.Equal("partial", d.State);
        // service_state < session < slot (byte order).
        var all = new EdgeRelayPacket { Type = EdgeRelayPacketType.VoiceStatus, Timestamp = 1, Sequence = 2, ServiceState = "ok", Session = 1, Slot = "up", State = "done" };
        Assert.Equal("{\"seq\":2,\"service_state\":\"ok\",\"session\":1,\"slot\":\"up\",\"state\":\"done\",\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}",
            EdgeRelayCodec.CanonicalJson(all));
        // A legacy packet (no session) encodes exactly as before.
        Assert.Equal(EdgeRelaySpeechTestVector.VoiceStatusCanonicalJson, EdgeRelayCodec.CanonicalJson(EdgeRelaySpeechTestVector.VoiceStatus));
        Assert.Null(EdgeRelayCodec.Decode(EdgeRelaySpeechTestVector.VoiceStatusCanonicalJson)!.Session);
    }

    [Fact]
    public void WrongTypedSession_IsIgnored()
    {
        var d = EdgeRelayCodec.Decode("{\"seq\":1,\"session\":\"3\",\"state\":\"listening\",\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}");
        Assert.NotNull(d);
        Assert.Null(d!.Session);
        Assert.Null(EdgeRelayCodec.Decode("{\"seq\":1,\"session\":true,\"state\":\"listening\",\"ts\":1.000,\"type\":\"voice_status\",\"v\":1}")!.Session);
    }

    [Fact]
    public void SpecVectors_PartialAndSession()
    {
        foreach (var name in new[] { "voice_status_listening_session", "voice_status_partial", "voice_status_done_session" })
        {
            var v = EdgeRelaySpecFile.Items("vectors").First(x => x.GetProperty("name").GetString() == name);
            var d = EdgeRelayCodec.Decode(v.GetProperty("canonical_json").GetString()!)!;
            Assert.Equal(7, d.Session);
        }
        var partial = EdgeRelayCodec.Decode(EdgeRelaySpecFile.Items("vectors")
            .First(x => x.GetProperty("name").GetString() == "voice_status_partial").GetProperty("canonical_json").GetString()!)!;
        Assert.Equal("今天天气不错，我们去\"公园\"吧", partial.Preview);
    }

    [Fact]
    public void WorstCasePartial_FitsOneDatagram()
    {
        // 1200 bytes of quotes: every byte doubles when escaped.
        var p = new EdgeRelayPacket
        {
            Type = EdgeRelayPacketType.VoiceStatus, Timestamp = 1735500010.15, Sequence = ulong.MaxValue,
            Sender = new string('s', 64), State = "partial", Session = int.MaxValue,
            Preview = new string('"', EdgeRelayCodec.MaxLivePreviewBytes),
        };
        string json = EdgeRelayCodec.CanonicalJson(p);
        byte[] wire = EdgeRelayCodec.Encode(p, EdgeRelayHmac.Compute(json, "k"));
        Assert.True(wire.Length <= EdgeRelaySpec.MaxPacketBytes, wire.Length + " bytes");
        // A full 30 s Chinese dictation (~5 characters / s, 3 bytes each) fits without cutting.
        Assert.True(30 * 5 * 3 <= EdgeRelayCodec.MaxLivePreviewBytes);
    }
}

public class VoiceLiveHudTests
{
    [Fact]
    public void Partial_IsAListeningCaption()
    {
        var s = VoiceRelayHud.Map("partial", "今天天气不错", null)!.Value;
        Assert.Equal(VoiceHudStyle.Listening, s.Style);
        Assert.Equal("今天天气不错", s.Caption);
        Assert.True(s.Persistent);
        Assert.Equal(VoiceRelayHud.ListeningSafetyMs, s.HoldMs);
        Assert.Null(VoiceRelayHud.Map("partial", "  \n ", null));
        Assert.Null(VoiceRelayHud.Map("partial", null, null));
        // The classic states never carry a caption.
        Assert.Null(VoiceRelayHud.Map("listening", "x", null)!.Value.Caption);
        Assert.Null(VoiceRelayHud.Map("done", "x", null)!.Value.Caption);
    }

    [Fact]
    public void LiveText_OneLineTailOnGraphemeBoundaries()
    {
        Assert.Equal("a b c", VoiceRelayHud.LiveText(" a\nb\tc "));
        Assert.Equal("", VoiceRelayHud.LiveText("\u0001\u0002"));
        int max = VoiceRelayHud.MaxCaptionElements;
        // Family emoji (one grapheme, 7 UTF-16 units) at the cut: never split.
        string family = "👨‍👩‍👧‍👦";
        string text = string.Concat(Enumerable.Repeat(family, max + 10));
        string live = VoiceRelayHud.LiveText(text);
        Assert.StartsWith("…", live);
        var info = new System.Globalization.StringInfo(live);
        Assert.Equal(max, info.LengthInTextElements);
        for (int i = 1; i < info.LengthInTextElements; i++) Assert.Equal(family, info.SubstringByTextElements(i, 1));
        Assert.EndsWith(family, live);
        string longZh = new string('字', max + 50) + "最后";
        Assert.EndsWith("最后", VoiceRelayHud.LiveText(longZh));
    }
}

public class VoicePreviewTrackerTests
{
    const string Mac = "mac-mini#1a2b";

    [Fact]
    public void NormalSession_ListeningCaptionProcessingDone()
    {
        var t = new VoicePreviewTracker();
        var l = t.OnStatus(Mac, "listening", 1, null, null)!.Value;
        Assert.Null(l.Caption);
        Assert.Equal(VoiceHudStyle.Listening, l.Style);
        Assert.Equal("今天", t.OnStatus(Mac, "partial", 1, "今天", null)!.Value.Caption);
        Assert.Equal("今天天气", t.OnStatus(Mac, "partial", 1, "今天天气", null)!.Value.Caption);
        var proc = t.OnStatus(Mac, "processing", 1, null, null)!.Value;
        Assert.Equal(VoiceHudStyle.Processing, proc.Style);
        Assert.Equal("今天天气", proc.Caption);
        Assert.Equal(VoiceRelayHud.CaptionProcessingHoldMs, proc.HoldMs);
        var done = t.OnStatus(Mac, "done", 1, "今天天气不错。", null)!.Value;
        Assert.Equal(VoiceHudStyle.Done, done.Style);
        Assert.Null(done.Caption);
        Assert.Equal("", t.Caption);
    }

    [Fact]
    public void LatePartial_AfterProcessingOrDone_IsIgnored()
    {
        var t = new VoicePreviewTracker();
        t.OnStatus(Mac, "listening", 1, null, null);
        t.OnStatus(Mac, "partial", 1, "今天", null);
        t.OnStatus(Mac, "processing", 1, null, null);
        Assert.Null(t.OnStatus(Mac, "partial", 1, "今天天", null));
        t.OnStatus(Mac, "done", 1, "今天天气。", null);
        Assert.Null(t.OnStatus(Mac, "partial", 1, "今天天气", null));
        Assert.Null(t.OnStatus(Mac, "processing", 1, null, null));
        Assert.Null(t.OnStatus(Mac, "done", 1, "今天天气。", null)); // duplicate end
        Assert.Equal("", t.Caption);
    }

    [Fact]
    public void OlderSession_IsIgnored_NewerSessionClearsOldCaption()
    {
        var t = new VoicePreviewTracker();
        t.OnStatus(Mac, "listening", 4, null, null);
        t.OnStatus(Mac, "partial", 4, "第四次", null);
        // Session 5 starts while a straggler of session 4 is still in flight.
        var fresh = t.OnStatus(Mac, "listening", 5, null, null)!.Value;
        Assert.Null(fresh.Caption);
        Assert.Equal("", t.Caption);
        Assert.Null(t.OnStatus(Mac, "partial", 4, "第四次晚到", null));
        Assert.Null(t.OnStatus(Mac, "done", 4, "第四次", null));
        Assert.Equal(5, t.Session);
        Assert.Equal("第五", t.OnStatus(Mac, "partial", 5, "第五", null)!.Value.Caption);
    }

    [Fact]
    public void LostListening_FirstPartialStartsTheSession()
    {
        var t = new VoicePreviewTracker();
        t.OnStatus(Mac, "listening", 1, null, null);
        t.OnStatus(Mac, "done", 1, "一", null);
        // Session 2's listening datagram was lost.
        var s = t.OnStatus(Mac, "partial", 2, "第二句", null)!.Value;
        Assert.Equal("第二句", s.Caption);
        Assert.True(t.Listening);
    }

    [Fact]
    public void NewSender_StartsOver()
    {
        var t = new VoicePreviewTracker();
        t.OnStatus(Mac, "listening", 9, null, null);
        t.OnStatus(Mac, "partial", 9, "旧", null);
        // The Mac app restarted: new sender id, session ids start at 1 again.
        var s = t.OnStatus("mac-mini#ffff", "partial", 1, "新", null)!.Value;
        Assert.Equal("新", s.Caption);
        Assert.Equal(1, t.Session);
    }

    [Fact]
    public void OldMacWithoutSession_BehavesAsBefore()
    {
        var t = new VoicePreviewTracker();
        Assert.Equal(VoiceRelayHud.Map("listening", null, null), t.OnStatus("old", "listening", null, null, null));
        Assert.Equal(VoiceRelayHud.Map("processing", null, null), t.OnStatus("old", "processing", null, null, null));
        Assert.Equal(VoiceRelayHud.Map("done", "你好", null), t.OnStatus("old", "done", null, "你好", null));
        // Next session: listening again, and a lost-listening processing still shows (no session to tell).
        Assert.Equal(VoiceRelayHud.Map("processing", null, null), t.OnStatus("old", "processing", null, null, null));
        Assert.Equal(VoiceRelayHud.Map("error", null, "x"), t.OnStatus("old", "error", null, null, "x"));
        Assert.Equal(VoiceRelayHud.Map("done", "a", null), t.OnStatus("old", "done", null, "a", null));
        // A session-less partial only inside a listening.
        Assert.Null(t.OnStatus("old", "partial", null, "x", null));
        t.OnStatus("old", "listening", null, null, null);
        Assert.Equal("x", t.OnStatus("old", "partial", null, "x", null)!.Value.Caption);
    }

    [Fact]
    public void UnknownState_ChangesNothing()
    {
        var t = new VoicePreviewTracker();
        t.OnStatus(Mac, "listening", 1, null, null);
        t.OnStatus(Mac, "partial", 1, "abc", null);
        Assert.Null(t.OnStatus(Mac, "teleporting", 2, "zzz", null));
        Assert.Equal("abc", t.Caption);
        Assert.Equal(1, t.Session);
    }

    [Fact]
    public void EmptyPartial_KeepsTheLastCaption()
    {
        var t = new VoicePreviewTracker();
        t.OnStatus(Mac, "listening", 1, null, null);
        t.OnStatus(Mac, "partial", 1, "abc", null);
        Assert.Null(t.OnStatus(Mac, "partial", 1, "   ", null));
        Assert.Equal("abc", t.Caption);
    }

    [Fact]
    public void ErrorOrCancel_ClearsTheCaption()
    {
        var t = new VoicePreviewTracker();
        t.OnStatus(Mac, "listening", 3, null, null);
        t.OnStatus(Mac, "partial", 3, "说到一半", null);
        var e = t.OnStatus(Mac, "error", 3, null, "语音输入已取消")!.Value;
        Assert.Equal(VoiceHudStyle.Error, e.Style);
        Assert.Null(e.Caption);
        Assert.Null(t.OnStatus(Mac, "partial", 3, "说到一半了", null));
    }

    [Fact]
    public void ListeningKeepalive_KeepsTheCaption_AndNeverComesBackAfterTheEnd()
    {
        var t = new VoicePreviewTracker();
        t.OnStatus(Mac, "listening", 8, null, null);
        t.OnStatus(Mac, "partial", 8, "我们明天", null);
        var keep = t.OnStatus(Mac, "listening", 8, null, null)!.Value;   // keepalive after a pause
        Assert.Equal("我们明天", keep.Caption);
        Assert.Equal(VoiceRelayHud.ListeningSafetyMs, keep.HoldMs);
        Assert.Equal("我们明天去公园", t.OnStatus(Mac, "partial", 8, "我们明天去公园", null)!.Value.Caption);
        t.OnStatus(Mac, "processing", 8, null, null);
        Assert.Null(t.OnStatus(Mac, "listening", 8, null, null));   // stale keepalive after processing
        t.OnStatus(Mac, "done", 8, "我们明天去公园。", null);
        Assert.Null(t.OnStatus(Mac, "listening", 8, null, null));   // stale keepalive after done
        Assert.NotNull(t.OnStatus(Mac, "listening", 9, null, null)); // the next session starts normally
    }

    [Fact]
    public void ProcessingWithoutCaption_IsTheClassicPill()
    {
        var t = new VoicePreviewTracker();
        t.OnStatus(Mac, "listening", 1, null, null);
        Assert.Equal(VoiceRelayHud.Map("processing", null, null), t.OnStatus(Mac, "processing", 1, null, null));
    }
}

public class CaptionLayoutTests
{
    // One unit per text element: easy to reason about.
    static double Unit(string _) => 1;

    [Fact]
    public void Cjk_BreaksAnywhere()
    {
        var lines = CaptionLayout.Wrap("今天天气不错我们去公园吧", 5, Unit);
        Assert.Equal(new[] { "今天天气不", "错我们去公", "园吧" }, lines);
    }

    [Fact]
    public void Latin_BreaksAtSpaces()
    {
        var lines = CaptionLayout.Wrap("hello big world again", 10, Unit);
        Assert.Equal(new[] { "hello big", "world", "again" }, lines);
        Assert.All(lines, l => Assert.True(l.Length <= 10));
    }

    [Fact]
    public void OverlongWord_IsSplit()
    {
        var lines = CaptionLayout.Wrap("supercalifragilistic", 8, Unit);
        Assert.Equal(new[] { "supercal", "ifragili", "stic" }, lines);
    }

    [Fact]
    public void ClosingPunctuation_NeverStartsALine()
    {
        var lines = CaptionLayout.Wrap("你好世界。再见", 4, Unit);
        Assert.Equal(new[] { "你好世界。", "再见" }, lines);
        var en = CaptionLayout.Wrap("abc def, ghi", 7, Unit);
        Assert.Equal(new[] { "abc def,", "ghi" }, en);
    }

    [Fact]
    public void Mixed_ChineseAndEnglish()
    {
        var lines = CaptionLayout.Wrap("打开 Visual Studio 然后", 10, Unit);
        Assert.Equal(new[] { "打开 Visual", "Studio 然后" }, lines);
    }

    [Fact]
    public void AppendingText_NeverReflowsEarlierLines()
    {
        string full = "今天天气不错，我们去公园散步吧，然后再去吃饭，晚上看电影。";
        List<string>? previous = null;
        for (int n = 1; n <= full.Length; n++)
        {
            var lines = CaptionLayout.Wrap(full[..n], 6, Unit);
            if (previous != null)
            {
                // Every complete earlier line stays identical (only the last one grows).
                for (int i = 0; i < previous.Count - 1; i++) Assert.Equal(previous[i], lines[i]);
            }
            previous = lines;
        }
    }

    [Fact]
    public void Tail_LastTwoLinesAndHiddenCount()
    {
        var (lines, hidden) = CaptionLayout.Tail(new[] { "a", "b", "c", "d" }, 2);
        Assert.Equal(new[] { "c", "d" }, lines);
        Assert.Equal(2, hidden);
        var (one, none) = CaptionLayout.Tail(new[] { "a" }, 2);
        Assert.Equal(new[] { "a" }, one);
        Assert.Equal(0, none);
    }

    [Fact]
    public void Empty_AndGraphemes()
    {
        Assert.Empty(CaptionLayout.Wrap("", 10, Unit));
        Assert.Empty(CaptionLayout.Wrap("   ", 10, Unit));
        // A ZWJ family emoji is one element: never split across lines.
        string family = "👨‍👩‍👧‍👦";
        var lines = CaptionLayout.Wrap(family + family + family, 2, Unit);
        Assert.Equal(new[] { family + family, family }, lines);
        Assert.True(CaptionLayout.IsCjk("中"));
        Assert.True(CaptionLayout.IsCjk("𠀀"));
        Assert.False(CaptionLayout.IsCjk("a"));
        Assert.True(CaptionLayout.IsNoLineStart("，"));
        Assert.False(CaptionLayout.IsNoLineStart("（"));
    }

    [Fact]
    public void RealWidths_NoLineOverflowsExceptHangingPunctuation()
    {
        // Latin narrow, CJK wide (like a real font).
        double W(string e) => CaptionLayout.IsCjk(e) ? 2 : 1;
        string text = "我们明天 meet at the station 然后一起去 the museum，好吗？";
        var lines = CaptionLayout.Wrap(text, 12, W);
        foreach (var l in lines)
        {
            double width = 0;
            var e = System.Globalization.StringInfo.GetTextElementEnumerator(l);
            var elems = new List<string>();
            while (e.MoveNext()) elems.Add(e.GetTextElement());
            foreach (var el in elems) width += W(el);
            bool hangs = CaptionLayout.IsNoLineStart(elems[^1]);
            Assert.True(width <= 12 || hangs && width - W(elems[^1]) <= 12, "'" + l + "' is " + width);
        }
        Assert.Equal(text.Replace(" ", ""), string.Concat(lines).Replace(" ", ""));
    }
}

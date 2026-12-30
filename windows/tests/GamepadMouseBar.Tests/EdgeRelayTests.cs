using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class EdgeRelayCodecTests
{
    [Fact]
    public void CanonicalJson_SortsKeysAlphabetically()
    {
        var p = new EdgeRelayPacket
        {
            Version = 1,
            Type = EdgeRelayPacketType.FnSlot,
            Slot = "up",
            Timestamp = 1735500000.000,
            Sequence = 42,
            Sender = "mac-mini",
        };
        string json = EdgeRelayCodec.CanonicalJson(p);
        Assert.Equal(EdgeRelayTestVector.ExpectedCanonicalJson, json);
    }

    [Fact]
    public void CanonicalJson_OmitsNullSlotAndSender()
    {
        var p = new EdgeRelayPacket
        {
            Version = 1,
            Type = EdgeRelayPacketType.ToggleMode,
            Timestamp = 1000.000,
            Sequence = 1,
        };
        string json = EdgeRelayCodec.CanonicalJson(p);
        Assert.DoesNotContain("slot", json);
        Assert.DoesNotContain("sender", json);
        Assert.Equal("{\"seq\":1,\"ts\":1000.000,\"type\":\"toggle_mode\",\"v\":1}", json);
    }

    [Fact]
    public void CanonicalJson_TimestampAlwaysThreeDecimals()
    {
        var p = new EdgeRelayPacket
        {
            Version = 1,
            Type = EdgeRelayPacketType.Ping,
            Timestamp = 1000.0,
            Sequence = 0,
        };
        string json = EdgeRelayCodec.CanonicalJson(p);
        Assert.Contains("1000.000", json);
    }

    [Fact]
    public void RoundTrip_EncodeSplitDecode()
    {
        var original = new EdgeRelayPacket
        {
            Version = 1,
            Type = EdgeRelayPacketType.VoiceDown,
            Timestamp = 1735500001.123,
            Sequence = 7,
            Sender = "test",
        };
        string json = EdgeRelayCodec.CanonicalJson(original);
        string hmac = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
        byte[] wire = EdgeRelayCodec.Encode(original, hmac);
        var split = EdgeRelayCodec.Split(wire, wire.Length);
        Assert.NotNull(split);
        Assert.Equal(json, split.Value.Json);
        Assert.Equal(hmac, split.Value.Hmac);
        var decoded = EdgeRelayCodec.Decode(split.Value.Json);
        Assert.NotNull(decoded);
        Assert.Equal(EdgeRelayPacketType.VoiceDown, decoded.Type);
        Assert.Equal(7ul, decoded.Sequence);
        Assert.Equal("test", decoded.Sender);
        Assert.InRange(decoded.Timestamp, 1735500001.122, 1735500001.124);
    }

    [Fact]
    public void Decode_RejectsUnknownVersion()
    {
        string json = "{\"v\":2,\"type\":\"ping\",\"ts\":1000.000,\"seq\":1}";
        Assert.Null(EdgeRelayCodec.Decode(json));
    }

    [Fact]
    public void Decode_RejectsUnknownType()
    {
        string json = "{\"v\":1,\"type\":\"explode\",\"ts\":1000.000,\"seq\":1}";
        Assert.Null(EdgeRelayCodec.Decode(json));
    }
}

public class EdgeRelayHmacTests
{
    [Fact]
    public void Compute_MatchesTestVector()
    {
        string hmac = EdgeRelayHmac.Compute(EdgeRelayTestVector.ExpectedCanonicalJson, EdgeRelayTestVector.Secret);
        Assert.Equal(EdgeRelayTestVector.ExpectedHmac, hmac);
    }

    [Fact]
    public void Verify_AcceptsCorrectHmac()
    {
        Assert.True(EdgeRelayHmac.Verify(
            EdgeRelayTestVector.ExpectedCanonicalJson,
            EdgeRelayTestVector.ExpectedHmac,
            EdgeRelayTestVector.Secret));
    }

    [Fact]
    public void Verify_RejectsWrongHmac()
    {
        Assert.False(EdgeRelayHmac.Verify(
            EdgeRelayTestVector.ExpectedCanonicalJson,
            "0000000000000000000000000000000000000000000000000000000000000000",
            EdgeRelayTestVector.Secret));
    }

    [Fact]
    public void Verify_RejectsWrongSecret()
    {
        Assert.False(EdgeRelayHmac.Verify(
            EdgeRelayTestVector.ExpectedCanonicalJson,
            EdgeRelayTestVector.ExpectedHmac,
            "wrong-secret"));
    }

    [Fact]
    public void Verify_CaseInsensitiveHex()
    {
        Assert.True(EdgeRelayHmac.Verify(
            EdgeRelayTestVector.ExpectedCanonicalJson,
            EdgeRelayTestVector.ExpectedHmac.ToUpperInvariant(),
            EdgeRelayTestVector.Secret));
    }
}

public class EdgeRelayNetworkTests
{
    [Theory]
    [InlineData("10.0.0.1", true)]
    [InlineData("10.255.255.255", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.15.0.1", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.0.1", true)]
    [InlineData("192.168.255.255", true)]
    [InlineData("192.169.0.1", false)]
    [InlineData("127.0.0.1", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.127.255.255", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.2.3.4", false)]
    public void IsPrivateIP_IPv4(string addr, bool expected) =>
        Assert.Equal(expected, EdgeRelayNetwork.IsPrivateIP(addr));

    [Theory]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fe80::1%eth0", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("2001:db8::1", false)]
    [InlineData("::ffff:192.168.1.1", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    public void IsPrivateIP_IPv6(string addr, bool expected) =>
        Assert.Equal(expected, EdgeRelayNetwork.IsPrivateIP(addr));

    [Theory]
    [InlineData("", false)]
    [InlineData("not-an-ip", false)]
    public void IsPrivateIP_Invalid(string addr, bool expected) =>
        Assert.Equal(expected, EdgeRelayNetwork.IsPrivateIP(addr));
}

public class EdgeRelayReplayWindowTests
{
    [Fact]
    public void AcceptsValidPacket()
    {
        var w = new EdgeRelayReplayWindow();
        double now = 1735500000.0;
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("mac", now, 1, now));
    }

    [Fact]
    public void RejectsOldTimestamp()
    {
        var w = new EdgeRelayReplayWindow();
        double now = 1735500000.0;
        Assert.Equal(EdgeRelayReplayWindow.Result.TimestampTooOld, w.Check("mac", now - 60, 1, now));
    }

    [Fact]
    public void RejectsFutureTimestamp()
    {
        var w = new EdgeRelayReplayWindow();
        double now = 1735500000.0;
        Assert.Equal(EdgeRelayReplayWindow.Result.TimestampTooNew, w.Check("mac", now + 60, 1, now));
    }

    [Fact]
    public void RejectsReplayedSequence()
    {
        var w = new EdgeRelayReplayWindow();
        double now = 1735500000.0;
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("mac", now, 5, now));
        Assert.Equal(EdgeRelayReplayWindow.Result.SequenceReplay, w.Check("mac", now, 5, now));
        Assert.Equal(EdgeRelayReplayWindow.Result.SequenceReplay, w.Check("mac", now, 4, now));
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("mac", now, 6, now));
    }

    [Fact]
    public void TracksPerSender()
    {
        var w = new EdgeRelayReplayWindow();
        double now = 1735500000.0;
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("a", now, 10, now));
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("b", now, 1, now));
        Assert.Equal(EdgeRelayReplayWindow.Result.SequenceReplay, w.Check("a", now, 10, now));
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("b", now, 2, now));
    }

    [Fact]
    public void EvictsLruSendersWhenOverCap()
    {
        var w = new EdgeRelayReplayWindow(maxAgeSec: 5.0);
        double baseTime = 1000.0;
        for (int i = 0; i < 70; i++)
        {
            double t = baseTime + i * 0.01;
            Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check($"s{i}", t, 1, t));
        }
        double now = baseTime + 1.0;
        // s0 was the oldest — evicted by LRU; can restart seq
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("s0", now, 1, now));
        // s69 was the newest — still tracked; replayed seq is rejected
        Assert.Equal(EdgeRelayReplayWindow.Result.SequenceReplay, w.Check("s69", now, 1, now));
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("s69", now, 2, now));
    }

    [Fact]
    public void SessionIdAllowsSequenceRestart()
    {
        var w = new EdgeRelayReplayWindow();
        double now = 1735500000.0;
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("mac#abc123", now, 10, now));
        Assert.Equal(EdgeRelayReplayWindow.Result.SequenceReplay, w.Check("mac#abc123", now, 5, now));
        Assert.Equal(EdgeRelayReplayWindow.Result.Ok, w.Check("mac#def456", now, 1, now));
    }
}

public class EdgeRelayTestVectorTests
{
    [Fact]
    public void CanonicalJson_MatchesCrossPlatform()
    {
        string json = EdgeRelayCodec.CanonicalJson(EdgeRelayTestVector.Packet);
        Assert.Equal(EdgeRelayTestVector.ExpectedCanonicalJson, json);
    }

    [Fact]
    public void Hmac_MatchesCrossPlatform()
    {
        string hmac = EdgeRelayHmac.Compute(EdgeRelayTestVector.ExpectedCanonicalJson, EdgeRelayTestVector.Secret);
        Assert.Equal(EdgeRelayTestVector.ExpectedHmac, hmac);
    }
}

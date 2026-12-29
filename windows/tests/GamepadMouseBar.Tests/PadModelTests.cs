using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>Layered controller model. Same vectors as Tests/macos/main.swift (milestone 2 section).</summary>
public class TransportTests
{
    [Theory]
    [InlineData(@"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#9&1", PadTransport.Bluetooth, true)]
    [InlineData(@"\\?\hid#vid_054c&pid_0ce6&mi_03#8&1", PadTransport.Usb, true)]
    [InlineData(@"\\?\hid#vid_054c&pid_0ce6#1&2", PadTransport.StreamVirtual, false)]
    [InlineData(@"\\?\hid#vhf#vid_054c&pid_0df2#1", PadTransport.StreamVirtual, true)]
    public void HidPaths_AreClassified(string path, PadTransport expected, bool confirmed)
    {
        var (t, c) = TransportClassifier.Classify(path);
        Assert.Equal(expected, t);
        Assert.Equal(confirmed, c);
    }

    [Fact]
    public void Ds5DongleMarkers_AreInferredWiredClass_AndLabelledTogetherWithUsb()
    {
        var (t, c) = TransportClassifier.Classify(@"\\?\hid#vid_054c&pid_0df2&mi_03#1", "DS5Dongle", "awalol");
        Assert.Equal(PadTransport.DongleUsb, t);
        Assert.False(c);
        Assert.True(PadTransport.DongleUsb.IsWiredClass());
        Assert.True(PadTransport.Usb.IsWiredClass());
        Assert.Equal("有线 / DS5Dongle", PadTransport.Usb.Label(true));
        Assert.Equal("Wired / DS5Dongle", PadTransport.DongleUsb.Label(false));
        Assert.Equal(PadTransport.XInput, TransportClassifier.Classify("", isXInput: true).Transport);
    }
}

public class IdentityTests
{
    [Fact]
    public void Mac_IsNormalised_AndReadFromThePairingReport()
    {
        Assert.Equal("a0ab51123456", PadIdentity.NormalizeMac("A0:AB:51:12:34:56"));
        Assert.Null(PadIdentity.NormalizeMac("000000000000"));
        Assert.Equal("a0ab51123456", PadIdentity.MacFromPairingReport(new byte[] { 0x09, 0x56, 0x34, 0x12, 0x51, 0xAB, 0xA0, 0x08 }));
        Assert.Null(PadIdentity.MacFromPairingReport(new byte[] { 0x05, 1, 2, 3, 4, 5, 6 }));
        Assert.Equal("mac:a0ab51123456", PadIdentity.StableKey(null, "a0ab51123456", PadFamily.DualSense, "x"));
        Assert.Equal("serial:sn42", PadIdentity.StableKey(null, "SN42", PadFamily.DualSense, "x"));
        Assert.Equal("model:Xbox:XInput 1", PadIdentity.StableKey(null, null, PadFamily.Xbox, "XInput 1"));
    }

    [Fact]
    public void BluetoothToDongleSwitch_KeepsTheKey()
    {
        var r = new IdentityResolver();
        string bt = r.Resolve("bt-path", "a0ab51123456", null, PadFamily.DualSenseEdge, PadTransport.Bluetooth, "Edge", 0);
        r.Depart("bt-path", 5);
        string usb = r.Resolve("usb-path", "A0:AB:51:12:34:56", null, PadFamily.DualSenseEdge, PadTransport.DongleUsb, "Edge", 6);
        Assert.Equal(bt, usb);
        Assert.Contains(r.DrainLog(), l => l.Contains("switched Bluetooth -> DongleUsb"));
    }

    [Fact]
    public void WithoutMac_TheOneDepartedPadOfThatFamilyIsInherited()
    {
        var r = new IdentityResolver();
        string edge = r.Resolve("a", "a0ab51123456", null, PadFamily.DualSenseEdge, PadTransport.Bluetooth, "Edge", 0);
        r.Depart("a", 1);
        Assert.Equal(edge, r.Resolve("b", null, null, PadFamily.DualSenseEdge, PadTransport.StreamVirtual, "Edge", 2));

        var late = new IdentityResolver();
        late.Resolve("a", "a0ab51123456", null, PadFamily.DualSense, PadTransport.Bluetooth, "DS", 0);
        late.Depart("a", 1);
        Assert.Equal("model:DualSense:DS", late.Resolve("b", null, null, PadFamily.DualSense, PadTransport.Usb, "DS", 100));

        var two = new IdentityResolver();
        two.Resolve("a", "a0ab51123456", null, PadFamily.DualSense, PadTransport.Bluetooth, "DS", 0);
        two.Resolve("b", "b0ab51123456", null, PadFamily.DualSense, PadTransport.Bluetooth, "DS", 0);
        two.Depart("a", 1); two.Depart("b", 1);
        Assert.Equal("model:DualSense:DS", two.Resolve("c", null, null, PadFamily.DualSense, PadTransport.Usb, "DS", 2));
    }

    [Fact]
    public void SeatAndMouseMode_SurviveATransportSwitch()
    {
        var r = new IdentityResolver();
        var seats = new ControllerMouseModes();
        string k1 = r.Resolve("bt", "a0ab51123456", null, PadFamily.DualSenseEdge, PadTransport.Bluetooth, "E", 0);
        string k2 = r.Resolve("kid", "b0ab51123456", null, PadFamily.DualSense, PadTransport.Bluetooth, "D", 0);
        seats.Sync(new[] { new SeatPad("bt", k1, 2), new SeatPad("kid", k2, 1) }, 0);
        Assert.True(seats.Toggle("kid"));
        r.Depart("bt", 3);
        seats.Sync(new[] { new SeatPad("kid", k2, 1) }, 3);
        string k3 = r.Resolve("usb", "a0ab51123456", null, PadFamily.DualSenseEdge, PadTransport.DongleUsb, "E", 4);
        seats.Sync(new[] { new SeatPad("kid", k2, 1), new SeatPad("usb", k3, 2) }, 4);
        Assert.True(seats.IsPrimary("usb"));
        Assert.True(seats.IsEnabled("usb"));
        Assert.True(seats.IsEnabled("kid"));
    }

    [Fact]
    public void Dedup_PrefersTheWiredSource()
    {
        var active = SourceDedup.Active(new[]
        {
            new SourceDedup.Source("bt", "mac:1", PadTransport.Bluetooth),
            new SourceDedup.Source("kid", "mac:2", PadTransport.Bluetooth),
            new SourceDedup.Source("usb", "mac:1", PadTransport.DongleUsb),
        });
        Assert.Equal(new[] { "kid", "usb" }, active);
    }
}

public class CapabilityTests
{
    [Fact]
    public void WiredEdgeWithAudio_IsFullPower()
    {
        var c = PadCapabilities.Derive(PadFamily.DualSenseEdge, PadTransport.DongleUsb,
            new PadObservations(SawEdgeBits: true, SawTouch: true, HapticAudioOutput: true, MicInput: true, HidLive: true));
        Assert.Equal(CapabilityLevel.Confirmed, c.Level(CapabilityKind.AudioHaptics));
        Assert.Equal(CapabilityLevel.Confirmed, c.Level(CapabilityKind.BuiltInMic));
        Assert.Equal(CapabilityLevel.Confirmed, c.Level(CapabilityKind.EdgeExtras));
    }

    [Fact]
    public void Bluetooth_DegradesWithTheWiredReason()
    {
        var c = PadCapabilities.Derive(PadFamily.DualSenseEdge, PadTransport.Bluetooth, new PadObservations(HidLive: true));
        Assert.Equal(CapabilityLevel.Unavailable(CapabilityReason.NeedsWired), c.Level(CapabilityKind.AudioHaptics));
        Assert.Equal(CapabilityLevel.Confirmed, c.Level(CapabilityKind.HidRumble));
        Assert.Contains(c.Describe(true), d => d.Kind == CapabilityKind.AudioHaptics && !d.Usable && d.Text.Contains("需要 DS5Dongle 或 USB 有线连接"));
        Assert.Contains(c.Describe(false), d => d.Text.Contains("Requires DS5Dongle or a wired USB connection"));
    }

    [Fact]
    public void StreamPad_StaysExtensible()
    {
        var s = PadCapabilities.Derive(PadFamily.DualSense, PadTransport.StreamVirtual, new PadObservations());
        Assert.Equal(CapabilityLevel.Unavailable(CapabilityReason.StreamUntested), s.Level(CapabilityKind.AudioHaptics));
        var seen = PadCapabilities.Derive(PadFamily.DualSense, PadTransport.StreamVirtual, new PadObservations(HapticAudioOutput: true));
        Assert.Equal(CapabilityLevel.Inferred, seen.Level(CapabilityKind.AudioHaptics));
        Assert.Equal(PadFamily.DualSenseEdge, PadCapabilities.Derive(PadFamily.DualSense, PadTransport.StreamVirtual, new PadObservations(SawEdgeBits: true)).Family);
        Assert.Equal(CapabilityLevel.Unavailable(CapabilityReason.EdgeNotForwarded), s.Level(CapabilityKind.EdgeExtras));
        Assert.Contains(s.Describe(true), d => d.Kind == CapabilityKind.EdgeExtras && !d.Usable && d.Text.Contains("需要 DS5Dongle 或 USB 有线连接的 Edge"));
        Assert.Equal(CapabilityLevel.Unavailable(CapabilityReason.NotEdge),
            PadCapabilities.Derive(PadFamily.DualSense, PadTransport.Bluetooth, new PadObservations()).Level(CapabilityKind.EdgeExtras));
        var xbox = PadCapabilities.Derive(PadFamily.Xbox, PadTransport.XInput, new PadObservations());
        Assert.False(xbox.Level(CapabilityKind.Touchpad).Usable);
        Assert.False(xbox.Level(CapabilityKind.HidRumble).Usable);
    }

    [Fact]
    public void RendererSelection_AudioThenRumbleThenNone()
    {
        var wired = PadCapabilities.Derive(PadFamily.DualSense, PadTransport.Usb, new PadObservations(HapticAudioOutput: true, HidLive: true));
        Assert.Equal(FeedbackRenderer.AudioHaptics, FeedbackRouting.Renderer(wired, true, audioReady: true));
        Assert.Equal(FeedbackRenderer.HidRumble, FeedbackRouting.Renderer(wired, true, audioReady: false));
        Assert.Equal(FeedbackRenderer.None, FeedbackRouting.Renderer(wired, false, audioReady: true));
        var bt = PadCapabilities.Derive(PadFamily.DualSense, PadTransport.Bluetooth, new PadObservations(HidLive: true));
        Assert.Equal(FeedbackRenderer.HidRumble, FeedbackRouting.Renderer(bt, true, audioReady: true));
        var xbox = PadCapabilities.Derive(PadFamily.Xbox, PadTransport.XInput, new PadObservations());
        Assert.Equal(FeedbackRenderer.None, FeedbackRouting.Renderer(xbox, true, audioReady: false));
        Assert.Equal(FeedbackRenderer.None, FeedbackRouting.Renderer(null, true, audioReady: true));
    }
}

public class HapticWaveformTests
{
    [Fact]
    public void Pulses_AreShortBoundedAndEndQuiet()
    {
        foreach (FeedbackIntent intent in Enum.GetValues<FeedbackIntent>())
        {
            var w = HapticWaveform.Synthesize(intent);
            Assert.NotEmpty(w);
            Assert.True(w.Length <= HapticWaveform.MaxDuration * HapticWaveform.SampleRate);
            Assert.All(w, v => Assert.InRange(v, -1f, 1f));
            Assert.True(Math.Abs(w[^1]) < 0.01);
        }
    }

    [Fact]
    public void OnlyChannels3And4_CarrySignal()
    {
        Assert.Equal(new float[] { 0, 0, 0.5f, 0.5f, 0, 0, -0.25f, -0.25f },
            HapticWaveform.Interleave(new[] { 0.5f, -0.25f }, 4, new[] { 2, 3 }));
        Assert.Equal(new[] { 2, 3 }, HapticWaveform.HapticChannels(4));
        Assert.Null(HapticWaveform.HapticChannels(2));
        Assert.True(ControllerAudio.IsController("Speakers (DualSense Wireless Controller)"));
        Assert.False(ControllerAudio.IsController("LG TV (NVIDIA High Definition Audio)"));
    }
}

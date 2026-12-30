using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class HdHapticsTests
{
    [Fact]
    public void EnableReport_HasCorrectSize_And_ReportId()
    {
        var report = DualSenseHapticsReport.EnableAudioHapticsUsb();
        Assert.Equal(DualSenseHapticsReport.UsbReportSize, report.Length);
        Assert.Equal(0x02, report[0]);
    }

    [Fact]
    public void EnableReport_SetsCompatibleVibration_ClearsHapticsSelect()
    {
        var report = DualSenseHapticsReport.EnableAudioHapticsUsb();
        Assert.Equal(0x01, report[1]); // valid_flag0: COMPATIBLE_VIBRATION only
        Assert.NotEqual(0, report[1] & 0x01); // COMPATIBLE_VIBRATION must be set
        Assert.Equal(0, report[1] & 0x02); // HAPTICS_SELECT must be clear
    }

    [Fact]
    public void EnableReport_DoesNotSetMuteControl()
    {
        var report = DualSenseHapticsReport.EnableAudioHapticsUsb();
        Assert.Equal(0x00, report[2]); // valid_flag1: not set
        Assert.Equal(0x00, report[10]); // MuteControl: not touched
    }

    [Fact]
    public void EnableReport_MotorBytesZero()
    {
        var report = DualSenseHapticsReport.EnableAudioHapticsUsb();
        Assert.Equal(0x00, report[3]); // right motor
        Assert.Equal(0x00, report[4]); // left motor
    }

    [Fact]
    public void EnableReport_AllOtherBytesAreZero()
    {
        var report = DualSenseHapticsReport.EnableAudioHapticsUsb();
        for (int i = 2; i < report.Length; i++)
            Assert.Equal(0x00, report[i]);
    }

    [Fact]
    public void EnableReport_FlagsAreDetected()
    {
        var enable = DualSenseHapticsReport.EnableAudioHapticsUsb();
        Assert.True(DualSenseHapticsReport.IsEnableAudioHaptics(enable));
        Assert.False(DualSenseHapticsReport.IsRumbleMode(enable));
    }

    [Fact]
    public void RumbleReport_FlagsAreDetected()
    {
        var rumble = new byte[63];
        rumble[0] = 0x02;
        rumble[1] = 0x03; // EnableRumbleEmulation | UseRumbleNotHaptics
        Assert.True(DualSenseHapticsReport.IsRumbleMode(rumble));
        Assert.False(DualSenseHapticsReport.IsEnableAudioHaptics(rumble));
    }

    [Fact]
    public void IsEnableAudioHaptics_RejectsHapticsSelectAlone()
    {
        var report = new byte[63];
        report[0] = 0x02;
        report[1] = 0x02; // HAPTICS_SELECT alone — this DISABLES audio haptics
        Assert.False(DualSenseHapticsReport.IsEnableAudioHaptics(report));
    }

    [Fact]
    public void IsEnableAudioHaptics_RejectsNonZeroMotors()
    {
        var report = DualSenseHapticsReport.EnableAudioHapticsUsb();
        report[3] = 0x40; // right motor nonzero
        Assert.False(DualSenseHapticsReport.IsEnableAudioHaptics(report));
    }

    [Fact]
    public void IsEnableAudioHaptics_RejectsShortReport()
    {
        Assert.False(DualSenseHapticsReport.IsEnableAudioHaptics(new byte[] { 0x02, 0x01 }));
    }

    [Fact]
    public void IsRumbleMode_RejectsWrongReportId()
    {
        var report = new byte[63];
        report[0] = 0x31; // BT report ID, not USB
        report[1] = 0x03;
        Assert.False(DualSenseHapticsReport.IsRumbleMode(report));
    }

    [Fact]
    public void FeedbackRouting_FallsBack_WhenAudioNotReady()
    {
        var caps = PadCapabilities.Derive(PadFamily.DualSenseEdge, PadTransport.DongleUsb,
            new PadObservations(HapticAudioOutput: true, HidLive: true));
        Assert.Equal(FeedbackRenderer.HidRumble, FeedbackRouting.Renderer(caps, true, audioReady: false));
    }

    [Fact]
    public void FeedbackRouting_ChoosesAudioHaptics_WhenReady()
    {
        var caps = PadCapabilities.Derive(PadFamily.DualSenseEdge, PadTransport.DongleUsb,
            new PadObservations(HapticAudioOutput: true, HidLive: true));
        Assert.Equal(FeedbackRenderer.AudioHaptics, FeedbackRouting.Renderer(caps, true, audioReady: true));
    }

    [Fact]
    public void FeedbackRouting_DisabledHaptics_ReturnsNone()
    {
        var caps = PadCapabilities.Derive(PadFamily.DualSenseEdge, PadTransport.DongleUsb,
            new PadObservations(HapticAudioOutput: true, HidLive: true));
        Assert.Equal(FeedbackRenderer.None, FeedbackRouting.Renderer(caps, false, audioReady: true));
    }

    // Waveform tests

    [Theory]
    [InlineData(FeedbackIntent.Click)]
    [InlineData(FeedbackIntent.Tick)]
    [InlineData(FeedbackIntent.Confirm)]
    [InlineData(FeedbackIntent.ModeChange)]
    [InlineData(FeedbackIntent.MouseOn)]
    [InlineData(FeedbackIntent.GamepadMode)]
    [InlineData(FeedbackIntent.Thock)]
    [InlineData(FeedbackIntent.VoiceOn)]
    [InlineData(FeedbackIntent.VoiceOff)]
    [InlineData(FeedbackIntent.AppLaunch)]
    public void Waveform_InRange_EndsNearZero(FeedbackIntent intent)
    {
        var w = HapticWaveform.Synthesize(intent);
        Assert.NotEmpty(w);
        Assert.True(w.Length <= (int)(HapticWaveform.MaxDuration * HapticWaveform.SampleRate) + 1);
        Assert.All(w, s => Assert.InRange(s, -1f, 1f));
        Assert.True(Math.Abs(w[^1]) < 0.05f, $"{intent} last sample should be near zero, was {w[^1]}");
        Assert.True(w.Max(Math.Abs) >= 0.5f, $"{intent} peak too low");
    }

    [Fact]
    public void MouseOn_HasDoublePulseStructure()
    {
        var spec = HapticWaveform.For(FeedbackIntent.MouseOn);
        Assert.Equal(2, spec.Pulses.Length);
        Assert.True(spec.TotalDuration > spec.Pulses[0].Duration + spec.Pulses[1].Duration,
            "total includes gap between pulses");
    }

    [Fact]
    public void ModeChange_HasDoublePulse()
    {
        var spec = HapticWaveform.For(FeedbackIntent.ModeChange);
        Assert.Equal(2, spec.Pulses.Length);
    }

    [Fact]
    public void GamepadMode_HasLowerFrequency()
    {
        var spec = HapticWaveform.For(FeedbackIntent.GamepadMode);
        Assert.True(spec.Pulses[0].Freq <= 120);
    }

    [Fact]
    public void VoiceOn_BrighterThanVoiceOff()
    {
        var von = HapticWaveform.For(FeedbackIntent.VoiceOn);
        var voff = HapticWaveform.For(FeedbackIntent.VoiceOff);
        Assert.True(von.Pulses[0].Amp > voff.Pulses[0].Amp);
        Assert.True(von.Pulses[0].Freq > voff.Pulses[0].Freq);
    }

    [Fact]
    public void Waveform_ParametersMatch_macOS()
    {
        // Click: freq=145, amp=0.88 (identical on both platforms)
        var click = HapticWaveform.For(FeedbackIntent.Click);
        Assert.Equal(145, click.Pulses[0].Freq);
        Assert.Equal(0.88, click.Pulses[0].Amp);
        // Confirm: freq=140, amp=0.90
        var confirm = HapticWaveform.For(FeedbackIntent.Confirm);
        Assert.Equal(140, confirm.Pulses[0].Freq);
        Assert.Equal(0.90, confirm.Pulses[0].Amp);
    }
}

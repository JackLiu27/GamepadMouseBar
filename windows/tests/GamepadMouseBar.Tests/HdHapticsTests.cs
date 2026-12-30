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

    static readonly FeedbackIntent[] AllIntents =
    {
        FeedbackIntent.Click, FeedbackIntent.Tick, FeedbackIntent.Confirm, FeedbackIntent.ModeChange,
        FeedbackIntent.MouseOn, FeedbackIntent.GamepadMode, FeedbackIntent.Thock, FeedbackIntent.VoiceOn,
        FeedbackIntent.VoiceOff, FeedbackIntent.AppLaunch,
    };

    /// <summary>The full-strength intents (voiceOff is the deliberately softer settle, tick the light detent).</summary>
    static readonly FeedbackIntent[] MainIntents =
    {
        FeedbackIntent.MouseOn, FeedbackIntent.GamepadMode, FeedbackIntent.VoiceOn,
        FeedbackIntent.AppLaunch, FeedbackIntent.Confirm, FeedbackIntent.Click, FeedbackIntent.Thock,
        FeedbackIntent.ModeChange,
    };

    /// <summary>Strongest DFT bin between 40 and 400 Hz (1 Hz steps).</summary>
    static int DominantFrequency(float[] w, double rate)
    {
        int best = 0; double bestMag = -1;
        for (int f = 40; f <= 400; f++)
        {
            double re = 0, im = 0;
            for (int i = 0; i < w.Length; i++)
            {
                double ph = 2 * Math.PI * f * i / rate;
                re += w[i] * Math.Cos(ph); im += w[i] * Math.Sin(ph);
            }
            double mag = re * re + im * im;
            if (mag > bestMag) { bestMag = mag; best = f; }
        }
        return best;
    }

    [Fact]
    public void Waveform_QSpec_FundamentalSnapAttackAmplitude()
    {
        foreach (var intent in AllIntents)
        {
            var s = HapticWaveform.For(intent);
            Assert.True(s.TotalDuration <= HapticWaveform.MaxDuration, intent + " total <= max");
            foreach (var p in s.Pulses)
            {
                Assert.InRange(p.Freq, 75, 95);
                Assert.InRange(p.HarmonicFreq, 190, 240);
                Assert.InRange(p.HarmonicDuration, 0.008, 0.012);
                Assert.InRange(p.AttackRamp, 0.0005, 0.0008);
                Assert.True(p.Offset + p.Duration <= s.TotalDuration + 1e-9, intent + " pulse inside total");
            }
        }
        foreach (var intent in MainIntents)
            Assert.True(HapticWaveform.For(intent).Pulses.Max(p => p.Amp) >= 0.95, intent + " amplitude >= 0.95");
    }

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
    public void Waveform_StartsAtZero_FastAttack_CleanFade(FeedbackIntent intent)
    {
        var w = HapticWaveform.Synthesize(intent);
        float peak = w.Max(Math.Abs);
        Assert.Equal(0f, w[0]);
        Assert.True(Math.Abs(w[^1]) < 1e-4f, intent + " ends at zero");
        int fadeSamples = (int)(0.002 * HapticWaveform.SampleRate);
        Assert.True(w[^fadeSamples..].Max(Math.Abs) < 0.1f * peak, intent + " clean fade-out");
        int half = Array.FindIndex(w, v => Math.Abs(v) >= 0.5f * peak);
        Assert.True(half >= 0 && half < 0.003 * HapticWaveform.SampleRate, intent + " reaches half peak within 3 ms");
        Assert.True(peak < 1f, intent + " soft saturation never hard-clips");
        // No discontinuities: tanh-shaped, tapered pulses move < 0.2 per sample.
        for (int i = 1; i < w.Length; i++) Assert.True(Math.Abs(w[i] - w[i - 1]) < 0.2f, intent + " smooth at " + i);
    }

    [Fact]
    public void Waveform_MainIntents_LoudAndLowFundamental()
    {
        foreach (var intent in MainIntents)
        {
            var w = HapticWaveform.Synthesize(intent);
            Assert.True(w.Max(Math.Abs) >= 0.9f, intent + " peak >= 0.9");
            Assert.InRange(DominantFrequency(w, HapticWaveform.SampleRate), 70, 105);
        }
        // The softer ones keep the same low fundamental.
        foreach (var intent in new[] { FeedbackIntent.VoiceOff, FeedbackIntent.Tick })
            Assert.InRange(DominantFrequency(HapticWaveform.Synthesize(intent), HapticWaveform.SampleRate), 70, 105);
        Assert.True(HapticWaveform.Synthesize(FeedbackIntent.VoiceOff).Max(Math.Abs) < HapticWaveform.Synthesize(FeedbackIntent.VoiceOn).Max(Math.Abs), "voiceOff softer");
    }

    [Fact]
    public void Waveform_IntentsAreDistinct()
    {
        var waves = AllIntents.Select(i => HapticWaveform.Synthesize(i)).ToArray();
        for (int a = 0; a < waves.Length; a++)
            for (int b = a + 1; b < waves.Length; b++)
            {
                var x = waves[a]; var y = waves[b];
                int n = Math.Max(x.Length, y.Length);
                double diff = 0, energy = 0;
                for (int i = 0; i < n; i++)
                {
                    double u = i < x.Length ? x[i] : 0, v = i < y.Length ? y[i] : 0;
                    diff += (u - v) * (u - v); energy += u * u + v * v;
                }
                Assert.True(diff / energy > 0.05, AllIntents[a] + " vs " + AllIntents[b] + " too similar");
            }
    }

    [Fact]
    public void Waveform_IntentCharacter()
    {
        var gm = HapticWaveform.For(FeedbackIntent.GamepadMode);
        Assert.Single(gm.Pulses);
        Assert.True(AllIntents.All(i => HapticWaveform.For(i).Pulses.Min(p => p.Freq) >= gm.Pulses[0].Freq), "gamepadMode is the deepest");
        var on = HapticWaveform.For(FeedbackIntent.MouseOn);
        Assert.True(on.Pulses[1].Freq > on.Pulses[0].Freq, "mouseOn rises");
        var mc = HapticWaveform.For(FeedbackIntent.ModeChange);
        Assert.True(mc.Pulses[1].Offset >= mc.Pulses[0].Duration + 0.015, "modeChange two clearly separate parts");
        var tick = HapticWaveform.For(FeedbackIntent.Tick).Pulses[0];
        Assert.True(AllIntents.Where(i => i != FeedbackIntent.Tick).All(i => HapticWaveform.For(i).TotalDuration > tick.Duration), "tick is the shortest");
        Assert.True(HapticWaveform.Synthesize(FeedbackIntent.Tick).Max(Math.Abs) < HapticWaveform.Synthesize(FeedbackIntent.Click).Max(Math.Abs), "tick lighter than click");
    }

    [Fact]
    public void MouseOn_TwoTapsWithGap()
    {
        var w = HapticWaveform.Synthesize(FeedbackIntent.MouseOn);
        int Ms(double s) => (int)(s * HapticWaveform.SampleRate);
        float gap = w[Ms(0.045)..Ms(0.058)].Max(Math.Abs);
        float second = w[Ms(0.062)..Ms(0.075)].Max(Math.Abs);
        Assert.True(gap < 0.05f, "mouseOn silent gap");
        Assert.True(second > 0.9f, "mouseOn second tap strong");
    }

    [Fact]
    public void VoiceOn_BrighterThanVoiceOff()
    {
        var von = HapticWaveform.For(FeedbackIntent.VoiceOn).Pulses[0];
        var voff = HapticWaveform.For(FeedbackIntent.VoiceOff).Pulses[0];
        Assert.True(von.Amp > voff.Amp);
        Assert.True(von.Freq > voff.Freq);
        Assert.True(von.HarmonicMix > voff.HarmonicMix);
        Assert.True(voff.BendTau > von.BendTau, "voiceOff settles downward more slowly");
    }

    [Fact]
    public void Waveform_ParametersMatch_macOS()
    {
        // Identical constants in Sources/padmodel.swift (Tests/macos/main.swift checks the same values).
        Assert.Equal(1.8, HapticWaveform.Drive);
        Assert.Equal(0.003, HapticWaveform.TailFade);
        Assert.Equal(new HapticWaveform.Pulse(0, 90, 0.30, 0.005, 225, 0.008, 0.50, 0.010, 0.95, 0.030, 0.0005), HapticWaveform.For(FeedbackIntent.Click).Pulses[0]);
        Assert.Equal(new HapticWaveform.Pulse(0, 85, 0.30, 0.006, 215, 0.012, 0.45, 0.016, 1.00, 0.042, 0.0006), HapticWaveform.For(FeedbackIntent.Confirm).Pulses[0]);
        Assert.Equal(new HapticWaveform.Pulse(0, 75, 0.25, 0.008, 190, 0.008, 0.30, 0.022, 1.00, 0.060, 0.0008), HapticWaveform.For(FeedbackIntent.GamepadMode).Pulses[0]);
        Assert.Equal(new HapticWaveform.Pulse(0.062, 92, 0.35, 0.006, 230, 0.010, 0.50, 0.016, 1.00, 0.046, 0.0006), HapticWaveform.For(FeedbackIntent.MouseOn).Pulses[1]);
        // Same formula: sample count and energy (sum of squares) agree with the macOS synthesis.
        var expected = new (FeedbackIntent Intent, int Samples, double Energy)[]
        {
            (FeedbackIntent.MouseOn, 5184, 640.1703), (FeedbackIntent.GamepadMode, 2880, 502.6289),
            (FeedbackIntent.VoiceOn, 1728, 252.8891), (FeedbackIntent.VoiceOff, 2208, 305.3975),
            (FeedbackIntent.AppLaunch, 2688, 354.4434), (FeedbackIntent.Click, 1440, 214.4660),
            (FeedbackIntent.Confirm, 2016, 354.5395), (FeedbackIntent.Tick, 960, 94.1683),
            (FeedbackIntent.ModeChange, 4176, 451.7999), (FeedbackIntent.Thock, 1824, 307.9117),
        };
        foreach (var (intent, samples, energy) in expected)
        {
            var w = HapticWaveform.Synthesize(intent);
            Assert.Equal(samples, w.Length);
            Assert.InRange(w.Sum(v => (double)v * v), energy - 0.01, energy + 0.01);
        }
    }
}

using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>Windows must feel exactly like the confirmed Mac 1.0x baseline (Part A, milestone 3).</summary>
public class CursorParityTests
{
    // Mac mini: 4K TV as "looks like 1920 x 1080", 1850 pt/s at full tilt, 1.0x.
    const double MacLogicalWidth = 1920;
    static double MacTraversalSeconds => MacLogicalWidth / StickMath.MaxCursorSpeed;

    [Theory]
    [InlineData(1920, 1080, 96)]    // 1080p 100 %
    [InlineData(1920, 1080, 120)]   // 1080p 125 %
    [InlineData(2560, 1440, 96)]    // 1440p 100 %
    [InlineData(2560, 1440, 144)]   // 1440p 150 %
    [InlineData(3840, 2160, 168)]   // JackPC: 4K @ 175 %
    [InlineData(3840, 2160, 192)]   // 4K @ 200 %
    [InlineData(3840, 2160, 96)]    // 4K @ 100 %
    public void FullTilt_CrossesTheScreenInTheSameTimeAsTheMac(int width, int height, int dpi)
    {
        Assert.Equal(MacTraversalSeconds, DisplayScale.TraversalSeconds(width, dpi), 9);
        Assert.Equal(0.9635, StickMath.MaxCursorSpeed * DisplayScale.Compute(dpi, width, height) / width, 4);
    }

    [Fact]
    public void JackPc_4K175_IsTwiceTheMacPointSpeed_InPhysicalPixels()
    {
        Assert.Equal(2.0, DisplayScale.Compute(168, 3840, 2160), 9);
        Assert.Equal(1.1 * 2.0, DisplayScale.Compute(168, 3840, 2160, 1.1), 9);
    }

    [Fact]
    public void AbsoluteMapping_HitsEveryPixelExactly()
    {
        foreach (var (origin, size) in new[] { (0, 3840), (0, 1920), (-1920, 5760), (0, 2560), (0, 1) })
            for (int x = origin; x < origin + size; x += Math.Max(1, size / 997))
                Assert.Equal(x, AbsoluteMapping.ToPixel(AbsoluteMapping.ToNormalized(x, origin, size), origin, size));
        Assert.Equal(3839, AbsoluteMapping.ToPixel(AbsoluteMapping.ToNormalized(3839, 0, 3840), 0, 3840));
        Assert.Equal(0, AbsoluteMapping.ToPixel(AbsoluteMapping.ToNormalized(-50, 0, 3840), 0, 3840));
        Assert.InRange(AbsoluteMapping.ToNormalized(99999, 0, 3840), 65500, 65535);
    }

    [Fact]
    public void LocalPads_KeepTheMac7msSmoothing_StreamedPadsGlide()
    {
        Assert.Equal(StickMath.StickSmoothTau, StickMath.AdaptiveTau(0));
        Assert.Equal(StickMath.StickSmoothTau, StickMath.AdaptiveTau(0.004));   // Bluetooth 250 Hz
        Assert.Equal(StickMath.StickSmoothTau, StickMath.AdaptiveTau(0.001));   // USB / DS5Dongle
        Assert.Equal(StickMath.StickSmoothTau, StickMath.AdaptiveTau(0.008));
        Assert.Equal(0.011, StickMath.AdaptiveTau(0.016), 9);                     // LAN 60 Hz
        Assert.Equal(StickMath.MaxAdaptiveTau, StickMath.AdaptiveTau(0.040));
    }

    [Fact]
    public void ReportCadence_IgnoresIdleGaps()
    {
        var t = new ReportIntervalTracker();
        double now = 1;
        for (int i = 0; i < 60; i++) { now += 0.016; t.Observe(now); }
        Assert.InRange(t.Interval, 0.0155, 0.0165);
        now += 2.0;                     // pad at rest: virtual pads only report on change
        t.Observe(now);
        Assert.InRange(t.Interval, 0.0155, 0.0165);
        t.Observe(now);                 // same report seen again on the next tick
        Assert.InRange(t.Interval, 0.0155, 0.0165);
    }

    [Fact]
    public void JitteryStream_GlidesSmootherThanTheRawSteps()
    {
        // A stick pushed to 0.8 whose value arrives in 16 ms bursts, sampled at 1000 Hz.
        double Run(double tau)
        {
            double raw = 0, smooth = 0, worst = 0, last = 0;
            for (int ms = 0; ms < 200; ms++)
            {
                if (ms % 16 == 0) raw = Math.Min(0.8, raw + 0.2);
                smooth = StickMath.SmoothStick(smooth, raw, 0.001, tau);
                worst = Math.Max(worst, Math.Abs(smooth - last));
                last = smooth;
            }
            return worst;
        }
        Assert.True(Run(StickMath.AdaptiveTau(0.016)) < Run(StickMath.StickSmoothTau));
    }
}

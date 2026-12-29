using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class MultiPadTests
{
    static ControllerMouseModes TwoPads()
    {
        var modes = new ControllerMouseModes();
        modes.Sync(new[] { "p1", "p2" });
        return modes;
    }

    [Fact]
    public void FullDropout_1PAlwaysReturnsInMouseMode_2PKeepsItsSetting()
    {
        var modes = TwoPads();
        modes.Toggle("p1");
        modes.Toggle("p2");
        modes.Sync(Array.Empty<string>(), 10);
        modes.Sync(new[] { "p1", "p2" }, 12);
        Assert.True(modes.IsEnabled("p1"));
        Assert.True(modes.IsEnabled("p2"));
    }

    [Fact]
    public void LongDropout_StartsOverWithFirstPadOn()
    {
        var modes = TwoPads();
        modes.Toggle("p1");
        modes.Sync(Array.Empty<string>(), 10);
        modes.Sync(Array.Empty<string>(), 100);
        modes.Sync(new[] { "p1" }, 100);
        Assert.True(modes.IsEnabled("p1"));
    }

    [Fact]
    public void AllPadsChangingSource_KeepsFirstPadOn()
    {
        var modes = TwoPads();
        modes.Sync(new[] { "xinput:0", "xinput:1" });
        Assert.True(modes.IsEnabled("xinput:0"));
        Assert.False(modes.IsEnabled("xinput:1"));
    }

    [Fact]
    public void WhilePaused_ToggleWakesOnlyThatPad()
    {
        var modes = TwoPads();
        Assert.False(modes.AnyActive(paused: true));
        Assert.True(modes.Toggle("p2", paused: true));
        Assert.True(modes.IsActive("p2", paused: true));
        Assert.False(modes.IsActive("p1", paused: true));
        Assert.False(modes.Toggle("p2", paused: true));
        Assert.False(modes.AnyActive(paused: true));
        Assert.True(modes.IsActive("p1", paused: false));
    }

    [Fact]
    public void Resume_BringsBackEnabledPadsOnly()
    {
        var modes = TwoPads();
        modes.Resume(stillPaused: true);
        Assert.True(modes.IsActive("p1", paused: true));
        Assert.False(modes.IsActive("p2", paused: true));
        modes.ClearOverrides();
        Assert.False(modes.AnyActive(paused: true));
    }

    [Fact]
    public void OptionsLong_FiresOnceAndIsNotAlsoAShortPress()
    {
        var g = new OptionsGesture();
        Assert.Equal(OptionsPress.None, g.Update("p1", true, false, 10.0, 2));
        Assert.Equal(OptionsPress.None, g.Update("p1", true, false, 11.9, 2));
        Assert.Equal(OptionsPress.Long, g.Update("p1", true, false, 12.0, 2));
        Assert.Equal(OptionsPress.None, g.Update("p1", true, false, 14.5, 2));
        Assert.Equal(OptionsPress.None, g.Update("p1", false, false, 14.6, 2));
        g.Update("p1", true, false, 15.0, 2);
        Assert.Equal(OptionsPress.Short, g.Update("p1", false, false, 15.2, 2));
    }

    [Fact]
    public void OptionsHolds_AreTrackedPerPad()
    {
        var g = new OptionsGesture();
        g.Update("p1", true, false, 0, 2);
        g.Update("p2", true, false, 1, 2);
        Assert.Equal(OptionsPress.Long, g.Update("p1", true, false, 2, 2));
        Assert.Equal(OptionsPress.None, g.Update("p2", true, false, 2, 2));
        Assert.Equal(OptionsPress.Long, g.Update("p2", true, false, 3, 2));
    }

    [Fact]
    public void BlockedOptionsPress_DoesNothing()
    {
        var g = new OptionsGesture();
        g.Update("p1", true, false, 0, 2);
        g.Update("p1", true, true, 0.1, 2);
        Assert.Equal(OptionsPress.None, g.Update("p1", true, false, 5, 2));
        Assert.Equal(OptionsPress.None, g.Update("p1", false, false, 5.1, 2));
    }

    [Fact]
    public void TouchOwner_StaysWithTheTouchingPad()
    {
        var a = new PadSnapshot { Connected = true, Id = "a" };
        var b = new PadSnapshot { Connected = true, Id = "b" };
        a.Touch0.Active = true;
        var owner = new TouchOwner();
        Assert.True(owner.Update(new[] { a, b }));
        b.Touch0 = new TouchContact { Active = true, X = 0.7 };
        Assert.False(owner.Update(new[] { a, b }));
        Assert.Equal(0, PadMerge.Merge(new[] { a, b }, owner.Id).Touch0.X);
        a.Touch0.Active = false;
        Assert.True(owner.Update(new[] { a, b }));
        Assert.Equal(0.7, PadMerge.Merge(new[] { a, b }, owner.Id).Touch0.X);
    }
}

public class CursorCadenceTests
{
    /// <summary>
    /// Steps a constant-speed cursor at the tick rate and samples it at the refresh rate.
    /// Returns the spread between the largest and smallest per-frame step, relative to the mean.
    /// </summary>
    static double FrameStepSpread(double tickHz, double refreshHz, double pxPerSecond)
    {
        double acc = 0;
        int x = 0, last = 0, tick = 0, min = int.MaxValue, max = 0;
        const int frames = 1440;
        for (int f = 1; f <= frames; f++)
        {
            for (; (tick + 1) / tickHz <= f / refreshHz; tick++)
            {
                acc += pxPerSecond / tickHz;
                var (step, rem) = StickMath.ConsumeTowardZero(acc);
                x += step; acc = rem;
            }
            min = Math.Min(min, x - last); max = Math.Max(max, x - last);
            last = x;
        }
        return (max - min) / (pxPerSecond / refreshHz);
    }

    [Fact]
    public void FullSpeedOn4K144_MovesEvenlyFrameToFrame()
    {
        double speed = StickMath.MaxCursorSpeed * DisplayScale.Compute(96, 3840, 2160);
        double old = FrameStepSpread(240, 144, speed);
        double now = FrameStepSpread(StickMath.CursorTickHz, 144, speed);
        Assert.True(old > 0.55, "240Hz spread=" + old);
        Assert.True(now < 0.20, "1000Hz spread=" + now);
    }

    [Fact]
    public void Distance_DoesNotDependOnTickRate()
    {
        foreach (double hz in new[] { 240.0, 1000.0 })
        {
            double acc = 0; int x = 0;
            for (int i = 0; i < hz; i++)
            {
                acc += StickMath.MaxCursorSpeed * StickMath.ClampDt(1 / hz);
                var (step, rem) = StickMath.ConsumeTowardZero(acc);
                x += step; acc = rem;
            }
            Assert.InRange(x, 1849, 1850);
        }
    }
}

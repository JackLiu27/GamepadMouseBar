using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>Right Back Paddle 0.5 s hold-to-toggle. Same rules as Sources/paddlehold.swift.</summary>
public class RightPaddleHoldTests
{
    static List<double> Fires(HoldGesture g, string id, IEnumerable<(double T, bool Down)> samples)
    {
        var fired = new List<double>();
        foreach (var (t, down) in samples)
            if (g.Update(id, down, blocked: false, t)) fired.Add(t);
        return fired;
    }

    static IEnumerable<(double, bool)> Trace(double from, double to, bool down, double step = 0.001)
    {
        for (double t = from; t <= to + 1e-9; t += step) yield return (t, down);
    }

    [Fact]
    public void ThresholdIsHalfASecond()
    {
        Assert.Equal(0.5, PaddleHold.ModeToggleSeconds);
        Assert.Equal(0.5, new HoldGesture().HoldSeconds);
    }

    [Theory]
    [InlineData("edge-local")]
    [InlineData("relay")]
    public void ShortTapIsIgnored(string id)
    {
        var g = new HoldGesture();
        var fired = Fires(g, id, Trace(0, 0.49, true).Append((0.495, false)));
        Assert.Empty(fired);
        Assert.False(g.IsPending(id));
    }

    [Theory]
    [InlineData("edge-local")]
    [InlineData("relay")]
    public void FiresOnceAtHalfSecondWhileHeld(string id)
    {
        var g = new HoldGesture();
        Assert.False(g.Update(id, true, false, 10.0));
        Assert.False(g.Update(id, true, false, 10.499));
        Assert.True(g.Update(id, true, false, 10.5));
        Assert.Empty(Fires(g, id, Trace(10.501, 14.0, true, 0.01)));
    }

    [Fact]
    public void ReleaseResetsForNextHold()
    {
        var g = new HoldGesture();
        Assert.Single(Fires(g, "p", Trace(0, 0.8, true, 0.01).Append((0.81, false))));
        Assert.Empty(Fires(g, "p", Trace(1.0, 1.3, true, 0.01).Append((1.31, false))));
        var second = Fires(g, "p", Trace(2.0, 3.0, true, 0.01));
        Assert.Single(second);
        Assert.InRange(second[0], 2.5 - 1e-9, 2.52);
    }

    [Fact]
    public void BlockedPressIsSpentUntilRelease()
    {
        // Console open, or the paddle is bound to something other than a mode toggle.
        var g = new HoldGesture();
        Assert.False(g.Update("p", true, blocked: true, 0));
        Assert.Empty(Fires(g, "p", Trace(0.01, 2.0, true, 0.01)));
        Assert.False(g.Update("p", false, false, 2.1));
        Assert.Single(Fires(g, "p", Trace(3.0, 3.6, true, 0.01)));
    }

    [Fact]
    public void PadsAreIndependentAndDepartedPadsAreForgotten()
    {
        var g = new HoldGesture();
        Assert.False(g.Update("a", true, false, 0));
        Assert.False(g.Update("b", true, false, 0.3));
        Assert.True(g.Update("a", true, false, 0.5));
        Assert.False(g.Update("b", true, false, 0.6));
        Assert.True(g.Update("b", true, false, 0.8));
        g.KeepOnly(new[] { "a" });
        Assert.False(g.IsPending("b"));
        Assert.False(g.Update("b", true, false, 0.9));
    }
}

using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class RelayDpadGuardTests
{
    const int Up = 0, Down = 1, Left = 2, Right = 3;
    const double Tick = 0.001;

    /// <summary>Guard + the engine's RepeatGate (normal mode Left = volume down: 0.34 s / 0.09 s).</summary>
    sealed class Sim
    {
        public readonly RelayDpadGuard Guard = new();
        readonly RepeatGate[] _gates = new RepeatGate[4];
        public readonly int[] Fired = new int[4];
        public readonly bool[] Raw = new bool[4];
        public bool Defer = true;
        public double Now = 10.0;

        public void Step()
        {
            for (int i = 0; i < 4; i++)
                if (_gates[i].Update(Guard.Filter(i, Raw[i], Defer, Now), Now, 0.34, 0.09)) Fired[i]++;
            Now += Tick;
        }

        public void Run(double seconds)
        {
            int n = (int)Math.Round(seconds / Tick);
            for (int k = 0; k < n; k++) Step();
        }

        public void FnSlot() => Guard.NoteFnSlot(Now);
    }

    [Fact]
    public void DpadAfterFnSlot_WithinWindow_Suppressed()
    {
        var s = new Sim { Defer = false };
        s.FnSlot();
        s.Run(0.020);
        s.Raw[Left] = true;
        s.Run(0.100);
        s.Raw[Left] = false;
        s.Run(0.050);
        Assert.Equal(0, s.Fired[Left]);
    }

    [Fact]
    public void DpadAfterFnSlot_HeldPastWindow_NoLeakNoRepeat_UntilReleased()
    {
        var s = new Sim();
        s.FnSlot();
        s.Run(0.010);
        s.Raw[Left] = true;
        s.Run(1.5);   // well past 300 ms and past the 0.34 s repeat delay
        Assert.Equal(0, s.Fired[Left]);
        s.Raw[Left] = false;
        s.Run(0.050);
        Assert.Equal(0, s.Fired[Left]);
        // Normal behaviour resumes with the next press.
        s.Raw[Left] = true;
        s.Run(0.100);
        Assert.Equal(1, s.Fired[Left]);
    }

    [Fact]
    public void DpadBeforeFnSlot_WithinDeferral_Suppressed()
    {
        var s = new Sim();
        s.Raw[Right] = true;
        s.Run(0.015);             // stream D-pad arrived 15 ms before the relay packet
        s.FnSlot();
        s.Run(0.600);
        Assert.Equal(0, s.Fired[Right]);
        s.Raw[Right] = false;
        s.Run(0.020);
        Assert.Equal(0, s.Fired[Right]);
    }

    [Fact]
    public void DpadTapReleasedBeforeFnSlot_WithinDeferral_Suppressed()
    {
        var s = new Sim();
        s.Raw[Left] = true;
        s.Run(0.030);
        s.Raw[Left] = false;
        s.Run(0.020);
        s.FnSlot();
        s.Run(0.200);
        Assert.Equal(0, s.Fired[Left]);
    }

    [Fact]
    public void FnSlotLaterThanDeferral_LeaksOneTapButNoRepeats()
    {
        // Documented limit: the tap already fired cannot be undone, but a held D-pad stops there.
        var s = new Sim();
        s.Raw[Left] = true;
        s.Run(RelayDpadGuard.DeferSeconds + 0.040);
        Assert.Equal(1, s.Fired[Left]);
        s.FnSlot();
        s.Run(1.0);
        Assert.Equal(1, s.Fired[Left]);
    }

    [Fact]
    public void AfterWindow_NormalPressFires()
    {
        var s = new Sim { Defer = false };
        s.FnSlot();
        s.Run(RelayDpadGuard.SuppressSeconds + 0.001);
        s.Raw[Left] = true;
        s.Step();
        Assert.Equal(1, s.Fired[Left]);
    }

    [Fact]
    public void JustInsideWindow_Suppressed_JustAfter_Allowed()
    {
        var g = new RelayDpadGuard();
        g.NoteFnSlot(5.0);
        Assert.True(g.Suppressing(5.299));
        Assert.False(g.Filter(Left, true, false, 5.299));
        Assert.False(g.Filter(Left, false, false, 5.2995));
        Assert.False(g.Suppressing(5.300));
        Assert.True(g.Filter(Left, true, false, 5.301));
    }

    [Fact]
    public void WithoutFnSlot_Deferred_PressFiresAfterDeferral_AndRepeats()
    {
        var s = new Sim();
        s.Raw[Left] = true;
        s.Run(RelayDpadGuard.DeferSeconds - 0.002);
        Assert.Equal(0, s.Fired[Left]);
        s.Run(0.004);
        Assert.Equal(1, s.Fired[Left]);
        s.Run(0.34 + 0.09 * 2 + 0.005);   // repeat delay then two repeat intervals
        Assert.Equal(4, s.Fired[Left]);
    }

    [Fact]
    public void WithoutFnSlot_QuickTapShorterThanDeferral_StillFiresOnce()
    {
        var s = new Sim();
        s.Raw[Right] = true;
        s.Run(0.020);
        s.Raw[Right] = false;
        s.Run(0.200);
        Assert.Equal(1, s.Fired[Right]);
    }

    [Fact]
    public void WithoutDeferral_PressPassesThroughImmediately()
    {
        // Local pads with an Fn bit (real Edge on this PC): unchanged behaviour.
        var s = new Sim { Defer = false };
        s.Raw[Up] = true;
        s.Step();
        Assert.Equal(1, s.Fired[Up]);
    }

    [Fact]
    public void UnrelatedDirectionHeldBeforeFnSlot_IsLatched_OthersNotHeldStayFree()
    {
        var s = new Sim { Defer = false };
        s.Raw[Up] = true;
        s.Run(0.500);                       // Up pressed long ago: fired + repeating
        int upBefore = s.Fired[Up];
        s.FnSlot();                         // held directions are latched (cannot repeat)
        s.Run(1.0);
        Assert.Equal(upBefore, s.Fired[Up]);
        s.Run(RelayDpadGuard.SuppressSeconds);
        s.Raw[Down] = true;                 // fresh press after the window: fires
        s.Step();
        Assert.Equal(1, s.Fired[Down]);
    }

    [Fact]
    public void NoteFnSlot_ReportsCaughtDirections()
    {
        var g = new RelayDpadGuard();
        g.Filter(Left, true, true, 1.0);    // pending
        g.Filter(Up, true, false, 1.0);     // passing, held
        Assert.Equal(2, g.NoteFnSlot(1.01));
        Assert.Equal(2, g.NoteFnSlot(1.02));      // both still held -> latched again
    }

    [Fact]
    public void Suppressed_FlagOnlyOnSwallowedRisingEdge()
    {
        var g = new RelayDpadGuard();
        g.NoteFnSlot(1.0);
        g.Filter(Left, true, false, 1.01, out bool first);
        g.Filter(Left, true, false, 1.02, out bool second);
        Assert.True(first);
        Assert.False(second);
    }

    [Fact]
    public void Reset_ClearsLatchAndPending()
    {
        var g = new RelayDpadGuard();
        g.Filter(Left, true, true, 1.0);
        g.Reset();
        // After reset the held button reads as a new rising edge (deferral off here).
        Assert.True(g.Filter(Left, true, false, 2.0));
    }
}

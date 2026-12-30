namespace GamepadMouseBar.Core;

/// <summary>
/// Keeps the D-pad's own Mouse Mode action (Page Up / Down, volume, switcher arrows) from leaking
/// when the Fn + D-pad combo was pressed on the Mac and relayed here as an Edge Relay fn_slot.
///
/// Why it leaks: while the Mac streams this PC (Nightjar / Vibepollo), the PC sees a plain virtual
/// DualSense (054C:0CE6) without the Fn bit. One Fn + ← press on the Mac produces two independent
/// network messages: the relay's fn_slot UDP packet and the stream's raw D-pad ← report. Either can
/// arrive first, by a few ms (or tens of ms on Wi-Fi).
///
/// Ordering on this side: the relay thread posts fn_slot to the engine command queue, which is
/// drained at the start of a cursor tick (1 ms active, 4 ms idle), before the tick reads the pads.
/// So when fn_slot is already here, the D-pad report seen in the same or a later tick is caught
/// by the suppression window; when the D-pad report is already here, the D-pad's RepeatGate would
/// fire on that rising edge immediately, before fn_slot exists. A tap cannot be taken back, so:
///
/// 1. Suppression window: fn_slot suppresses every D-pad rising edge for <see cref="SuppressSeconds"/>
///    (300 ms). A suppressed direction is latched until it is released: it never fires (nor
///    repeats) while still held, even after the window ends.
/// 2. Deferral (only while <c>defer</c> is true: Edge Relay running and a pad without the Fn bit is
///    driving the mouse): a D-pad rising edge is held back for <see cref="DeferSeconds"/>. If fn_slot
///    arrives in that time, the press is dropped and latched until release. Otherwise it fires
///    (late by the deferral, even when the button was already released: a quick tap is not lost)
///    and then behaves normally, including RepeatGate repeats.
/// 3. fn_slot also latches any direction that is held right now, so a press that already fired
///    (fn_slot later than the deferral) cannot keep repeating.
///
/// Limits: an fn_slot that arrives more than <see cref="DeferSeconds"/> after its D-pad report
/// still leaks one tap (only its repeats are stopped). D-pad presses on pads that do have the Fn
/// bit (a real Edge on this PC) are not deferred; their combos keep using the local Fn path.
/// Local presses within 300 ms after a relayed fn_slot are dropped too (all four directions: a
/// relayed combo can only come from the Mac, whose stream D-pad is the one we must swallow).
/// </summary>
public sealed class RelayDpadGuard
{
    public const double SuppressSeconds = 0.300;
    public const double DeferSeconds = 0.080;
    public const int Directions = 4;   // FnShortcuts.Slots order: up, down, left, right

    struct DirState
    {
        public bool Raw;
        public double? PendingSince;
        public bool Latched;
    }

    readonly DirState[] _dirs = new DirState[Directions];
    double _suppressUntil = double.NegativeInfinity;

    public bool Suppressing(double now) => now < _suppressUntil;

    /// <summary>An Edge Relay fn_slot arrived. Returns how many directions it cancelled or latched.</summary>
    public int NoteFnSlot(double now)
    {
        _suppressUntil = now + SuppressSeconds;
        int caught = 0;
        for (int i = 0; i < Directions; i++)
        {
            ref var d = ref _dirs[i];
            bool hit = d.PendingSince != null || d.Raw;
            d.PendingSince = null;
            if (d.Raw) d.Latched = true;
            if (hit) caught++;
        }
        return caught;
    }

    /// <summary>
    /// Feed the raw state of one direction every tick; returns the state the D-pad action should see.
    /// <paramref name="suppressed"/> is true on the tick a rising edge is swallowed (for logging).
    /// </summary>
    public bool Filter(int direction, bool raw, bool defer, double now, out bool suppressed)
    {
        suppressed = false;
        ref var d = ref _dirs[direction];
        bool rising = raw && !d.Raw;
        d.Raw = raw;
        if (!raw) d.Latched = false;
        if (d.Latched) return false;

        if (rising)
        {
            if (now < _suppressUntil)
            {
                d.Latched = true;
                d.PendingSince = null;
                suppressed = true;
                return false;
            }
            if (defer)
            {
                d.PendingSince = now;
                return false;
            }
            return true;
        }
        if (d.PendingSince is double since)
        {
            if (now - since < DeferSeconds) return false;
            d.PendingSince = null;
            // Released before the deferral ended: still one tick of "pressed", so the RepeatGate
            // fires exactly one tap and sees the release on the next tick.
            return true;
        }
        return raw;
    }

    public bool Filter(int direction, bool raw, bool defer, double now) => Filter(direction, raw, defer, now, out _);

    /// <summary>Forget everything (pads gone). The suppression window is kept.</summary>
    public void Reset()
    {
        for (int i = 0; i < Directions; i++) _dirs[i] = default;
    }
}

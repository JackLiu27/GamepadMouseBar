namespace GamepadMouseBar.Core;

/// <summary>
/// HID and XInput pads are read side by side, so a 2P Xbox pad works next to a 1P DualSense.
/// Some stacks (Steam Input, DS4Windows-style drivers) also expose a DualSense as an XInput copy
/// of itself. A copy is recognised by behaviour: its sticks move in lock-step with one HID pad.
/// Matching held buttons count a little too, mismatches count against. A pair becomes a mirror at
/// <see cref="MirrorScore"/> and stops being one when the score falls back to zero.
/// </summary>
public sealed class XInputMirrorFilter
{
    public const int MirrorScore = 40;
    public const int MaxScore = 400;
    public const double MovingThreshold = 0.30;
    public const double StickTolerance = 0.08;

    readonly Dictionary<(string X, string H), int> _scores = new();
    readonly HashSet<(string X, string H)> _mirrors = new();

    public bool IsMirror(string xinputId) => _mirrors.Any(m => m.X == xinputId);

    /// <summary>Returns the XInput pads that are not copies of one of the HID pads.</summary>
    public List<PadSnapshot> Filter(IReadOnlyList<PadSnapshot> hidPads, IReadOnlyList<PadSnapshot> xinputPads)
    {
        var live = new HashSet<(string, string)>();
        var result = new List<PadSnapshot>(xinputPads.Count);
        foreach (var x in xinputPads)
        {
            bool mirror = false;
            foreach (var h in hidPads)
            {
                var key = (x.Id, h.Id);
                live.Add(key);
                int score = Math.Clamp(_scores.GetValueOrDefault(key) + Evidence(x, h), -MaxScore, MaxScore);
                _scores[key] = score;
                if (score >= MirrorScore) _mirrors.Add(key);
                else if (score <= 0) _mirrors.Remove(key);
                if (_mirrors.Contains(key)) mirror = true;
            }
            if (!mirror) result.Add(x);
        }
        foreach (var key in _scores.Keys.Where(k => !live.Contains(k)).ToList())
        {
            _scores.Remove(key);
            _mirrors.Remove(key);
        }
        return result;
    }

    /// <summary>Per-tick evidence that <paramref name="x"/> is a copy of <paramref name="h"/>.</summary>
    public static int Evidence(PadSnapshot x, PadSnapshot h)
    {
        bool xMoving = Mag(x.LeftX, x.LeftY) > MovingThreshold || Mag(x.RightX, x.RightY) > MovingThreshold;
        bool hMoving = Mag(h.LeftX, h.LeftY) > MovingThreshold || Mag(h.RightX, h.RightY) > MovingThreshold;
        uint bx = x.ButtonMask & PadButtons.XInputVisible;
        uint bh = h.ButtonMask & PadButtons.XInputVisible;
        if (!xMoving && !hMoving)
        {
            if (bx == 0 && bh == 0) return 0;
            return bx == bh ? 1 : -2;
        }
        bool sticks = Math.Abs(x.LeftX - h.LeftX) < StickTolerance && Math.Abs(x.LeftY - h.LeftY) < StickTolerance
            && Math.Abs(x.RightX - h.RightX) < StickTolerance && Math.Abs(x.RightY - h.RightY) < StickTolerance;
        if (!sticks) return -3;
        return bx == bh ? 2 : 1;
    }

    static double Mag(double x, double y) => Math.Sqrt(x * x + y * y);
}

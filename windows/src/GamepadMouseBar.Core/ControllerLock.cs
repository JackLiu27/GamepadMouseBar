namespace GamepadMouseBar.Core;

/// <summary>
/// Per-controller mouse-mode flags for couch multi-controller use.
/// The first sole controller starts with mouse mode on. Later controllers
/// join with mouse mode off and never change anyone else's flag.
/// Right back paddle or a 2-second Options/Menu hold toggles only that pad.
/// </summary>
public sealed class ControllerMouseModes
{
    readonly Dictionary<string, bool> _enabled = new(StringComparer.Ordinal);
    readonly List<string> _connected = new();

    public IReadOnlyList<string> Connected => _connected;
    public bool AnyEnabled => _connected.Any(id => IsEnabled(id));

    public void Sync(IReadOnlyList<string> ids)
    {
        var next = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in ids)
        {
            if (string.IsNullOrWhiteSpace(raw) || !seen.Add(raw)) continue;
            next.Add(raw);
        }

        bool hadControllers = _connected.Count > 0;
        bool anyEnabledBefore = AnyEnabled;
        var keep = new HashSet<string>(next, StringComparer.Ordinal);
        foreach (var id in _enabled.Keys.Where(id => !keep.Contains(id)).ToList())
            _enabled.Remove(id);

        foreach (var id in next)
        {
            if (_enabled.ContainsKey(id)) continue;
            // First pad on an empty seat starts in mouse mode. Later pads join muted.
            // If the previous pad vanished and exactly one replacement appears, keep
            // mouse mode on so a HID→XInput ID change or reconnect cannot strand input.
            if (!hadControllers)
                _enabled[id] = id == next[0];
            else if (next.Count == 1 && (anyEnabledBefore || !AnyEnabled))
                _enabled[id] = true;
            else
                _enabled[id] = false;
        }

        _connected.Clear();
        _connected.AddRange(next);
    }

    public bool IsEnabled(string? id) =>
        !string.IsNullOrEmpty(id) && _enabled.TryGetValue(id, out bool on) && on;

    public bool Toggle(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || !_enabled.ContainsKey(id)) return false;
        _enabled[id] = !_enabled[id];
        return _enabled[id];
    }
}

public static class PadMerge
{
    /// <summary>
    /// Combine pads whose mouse mode is on. Idle sticks must not zero out a
    /// moving stick from another enabled controller.
    /// </summary>
    public static PadSnapshot Merge(IEnumerable<PadSnapshot> pads)
    {
        var result = new PadSnapshot();
        double bestL = 0, bestR = 0;
        bool any = false;
        bool tookTouch = false;
        foreach (var pad in pads)
        {
            if (pad == null || !pad.Connected) continue;
            any = true;
            if (string.IsNullOrEmpty(result.Name)) result.Name = pad.Name;
            result.IsDualSense |= pad.IsDualSense;
            result.IsDualSenseEdge |= pad.IsDualSenseEdge;
            result.HidLive |= pad.HidLive;

            double lm = Math.Sqrt(pad.LeftX * pad.LeftX + pad.LeftY * pad.LeftY);
            double rm = Math.Sqrt(pad.RightX * pad.RightX + pad.RightY * pad.RightY);
            if (lm > bestL) { bestL = lm; result.LeftX = pad.LeftX; result.LeftY = pad.LeftY; }
            if (rm > bestR) { bestR = rm; result.RightX = pad.RightX; result.RightY = pad.RightY; }

            result.LeftTrigger = Math.Max(result.LeftTrigger, pad.LeftTrigger);
            result.RightTrigger = Math.Max(result.RightTrigger, pad.RightTrigger);
            result.DpadUp |= pad.DpadUp;
            result.DpadDown |= pad.DpadDown;
            result.DpadLeft |= pad.DpadLeft;
            result.DpadRight |= pad.DpadRight;
            result.Cross |= pad.Cross;
            result.Circle |= pad.Circle;
            result.Square |= pad.Square;
            result.Triangle |= pad.Triangle;
            result.L1 |= pad.L1;
            result.R1 |= pad.R1;
            result.L2Digital |= pad.L2Digital;
            result.R2Digital |= pad.R2Digital;
            result.Create |= pad.Create;
            result.Options |= pad.Options;
            result.L3 |= pad.L3;
            result.R3 |= pad.R3;
            result.Ps |= pad.Ps;
            result.Mute |= pad.Mute;
            result.FnL |= pad.FnL;
            result.FnR |= pad.FnR;
            result.LeftPaddle |= pad.LeftPaddle;
            result.RightPaddle |= pad.RightPaddle;

            bool padTouch = pad.Touch0.Active || pad.Touch1.Active || pad.TouchpadClick;
            if (!tookTouch && padTouch)
            {
                result.Touch0 = pad.Touch0;
                result.Touch1 = pad.Touch1;
                result.TouchpadClick = pad.TouchpadClick;
                result.Id = pad.Id;
                tookTouch = true;
            }
        }
        result.Connected = any;
        if (string.IsNullOrEmpty(result.Id) && any)
            result.Id = pads.FirstOrDefault(p => p.Connected)?.Id ?? "";
        return result;
    }
}

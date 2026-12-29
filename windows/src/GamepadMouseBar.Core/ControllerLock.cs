namespace GamepadMouseBar.Core;

/// <summary>
/// Per-controller mouse mode for couch multi-controller use.
/// The first controller starts on, later ones join off, and a toggle only affects its own pad.
/// While the app is paused (game in front, or paused from the tray) a pad can opt back in
/// with an override, which leaves every other pad paused.
/// Read from the UI thread while the engine thread updates it.
/// </summary>
public sealed class ControllerMouseModes
{
    /// <summary>A pad that drops out and returns within this window keeps its setting.</summary>
    public const double ReconnectGraceSeconds = 30;

    readonly object _gate = new();
    readonly Dictionary<string, bool> _enabled = new(StringComparer.Ordinal);
    readonly HashSet<string> _overrides = new(StringComparer.Ordinal);
    readonly Dictionary<string, (bool On, bool Override, double At)> _dropped = new(StringComparer.Ordinal);
    readonly List<string> _connected = new();

    public IReadOnlyList<string> Connected { get { lock (_gate) return _connected.ToArray(); } }
    public bool AnyEnabled { get { lock (_gate) return _connected.Any(Flag); } }
    public bool AnyOverride { get { lock (_gate) return _overrides.Count > 0; } }

    public void Sync(IReadOnlyList<string> ids, double now = 0)
    {
        lock (_gate)
        {
            if (ids.SequenceEqual(_connected)) return;
            var next = ids.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();

            bool wasEmpty = _connected.Count == 0;
            bool anyBefore = _connected.Any(Flag);
            bool anyKept = false;
            foreach (var id in _connected)
            {
                if (next.Contains(id)) { anyKept = true; continue; }
                _dropped[id] = (Flag(id), _overrides.Remove(id), now);
                _enabled.Remove(id);
            }
            foreach (var id in _dropped.Where(d => now - d.Value.At > ReconnectGraceSeconds).Select(d => d.Key).ToList())
                _dropped.Remove(id);

            foreach (var id in next)
            {
                if (_enabled.ContainsKey(id)) continue;
                if (_dropped.Remove(id, out var old))
                {
                    _enabled[id] = old.On;
                    if (old.Override) _overrides.Add(id);
                }
                else if (wasEmpty)
                    _enabled[id] = id == next[0];
                else
                    // When every pad is replaced in one step, they are the same pads under new IDs (HID to XInput).
                    _enabled[id] = !anyKept && id == next[0] && anyBefore;
            }

            _connected.Clear();
            _connected.AddRange(next);
        }
    }

    public bool IsEnabled(string? id)
    {
        lock (_gate) return id != null && Flag(id);
    }

    /// <summary>Whether this pad drives the mouse right now.</summary>
    public bool IsActive(string id, bool paused)
    {
        lock (_gate) return Active(id, paused);
    }

    public bool AnyActive(bool paused)
    {
        lock (_gate) return _connected.Any(id => Active(id, paused));
    }

    /// <summary>Flips what the player sees for this pad and returns the new state.</summary>
    public bool Toggle(string? id, bool paused = false)
    {
        lock (_gate)
        {
            if (id == null || !_enabled.ContainsKey(id)) return false;
            bool turnOn = !Active(id, paused);
            if (paused)
            {
                // Leave the flag on when turning off, so the mouse returns when the pause ends.
                if (turnOn) { _enabled[id] = true; _overrides.Add(id); }
                else _overrides.Remove(id);
            }
            else
            {
                _enabled[id] = turnOn;
                _overrides.Remove(id);
            }
            return turnOn;
        }
    }

    /// <summary>Resume from the tray: every enabled pad comes back, or the first one if all are off.</summary>
    public void Resume(bool stillPaused)
    {
        lock (_gate)
        {
            if (_connected.Count > 0 && !_connected.Any(Flag)) _enabled[_connected[0]] = true;
            _overrides.Clear();
            if (stillPaused) _overrides.UnionWith(_connected.Where(Flag));
        }
    }

    public void ClearOverrides()
    {
        lock (_gate) _overrides.Clear();
    }

    bool Flag(string id) => _enabled.TryGetValue(id, out bool on) && on;
    bool Active(string id, bool paused) => Flag(id) && (!paused || _overrides.Contains(id));
}

/// <summary>
/// Picks the one pad that feeds the touchpad gesture engine, so contacts from two pads
/// never mix. Ownership moves only when the current owner is not touching.
/// </summary>
public sealed class TouchOwner
{
    public string Id { get; private set; } = "";

    /// <summary>Returns true when ownership changed.</summary>
    public bool Update(IReadOnlyList<PadSnapshot> pads)
    {
        var owner = pads.FirstOrDefault(p => p.Id == Id);
        if (owner?.Touching == true) return false;
        string next = pads.FirstOrDefault(p => p.Touching)?.Id ?? owner?.Id ?? "";
        if (next == Id) return false;
        Id = next;
        return true;
    }
}

public static class PadSource
{
    /// <summary>
    /// A DualSense can also show up as an XInput copy of itself, so only one source is used.
    /// HID wins as soon as a HID pad has sent real input. Until then an XInput pad may take
    /// over, because a virtual HID pad can sit there without ever receiving any.
    /// </summary>
    public static bool NeedsXInput(IReadOnlyList<PadSnapshot> hidPads) => !hidPads.Any(p => p.Used);
}

public static class PadMerge
{
    /// <summary>
    /// Combine pads whose mouse mode is on. Idle sticks must not zero out a
    /// moving stick from another enabled controller.
    /// </summary>
    public static PadSnapshot Merge(IReadOnlyList<PadSnapshot> pads, string touchOwner = "")
    {
        var result = new PadSnapshot();
        double bestL = 0, bestR = 0;
        foreach (var pad in pads)
        {
            if (!pad.Connected) continue;
            result.Connected = true;
            if (result.Id.Length == 0) { result.Id = pad.Id; result.Name = pad.Name; }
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

            if (pad.Id == touchOwner)
            {
                result.Touch0 = pad.Touch0;
                result.Touch1 = pad.Touch1;
                result.TouchpadClick = pad.TouchpadClick;
            }
        }
        return result;
    }
}

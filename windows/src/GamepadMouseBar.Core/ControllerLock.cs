namespace GamepadMouseBar.Core;

/// <summary>One controller as the seat manager sees it.</summary>
/// <param name="Id">Per-connection id (HID path or "xinput:N").</param>
/// <param name="StableKey">Identity that survives reconnects; empty means "use Id".</param>
/// <param name="Rank">2 = DualSense Edge, 1 = DualSense, 0 = anything else.</param>
/// <param name="Used">The pad has produced real input. Only used pads can be elected 1P.</param>
public readonly record struct SeatPad(string Id, string StableKey, int Rank, bool Used = true);

/// <summary>
/// 1P / 2P seats and per-controller mouse mode for couch multi-controller use. Same rules and
/// test vectors as the macOS SeatManager (Sources/controllerlock.swift):
/// 1. The 1P ("primary") starts with mouse mode on; every other controller joins off.
/// 2. Each controller toggles only its own flag. Turning one on is additive; 2P never steals 1P.
/// 3. A pad that drops out and returns within <see cref="ReconnectGraceSeconds"/> keeps its setting.
/// 4. The primary is remembered by stable identity and regains mouse mode when it returns.
/// 5. Election prefers a remembered primary, then DualSense Edge, then DualSense, then order.
///    A better candidate that arrives within <see cref="SettleSeconds"/> of an election takes over.
/// 6. Fallback: a sole connected pad nobody switched off is turned on after <see cref="SettleSeconds"/>.
/// 7. After everyone left (stream exit) the returning 1P is always back in mouse mode, and a pad
///    that has produced input always outranks one that has not (stale / neutral-only virtual pads).
/// While the app is paused (game in front, or paused from the tray) a pad can opt back in
/// with an override, which leaves every other pad paused.
/// Owned by the engine thread; the lock only protects the occasional UI read.
/// </summary>
public sealed class ControllerMouseModes
{
    /// <summary>A pad that drops out and returns within this window keeps its setting.</summary>
    public const double ReconnectGraceSeconds = 30;
    /// <summary>Pads that (re)connect together within this window are seated by preference, not arrival order.</summary>
    public const double SettleSeconds = 2.0;

    readonly object _gate = new();
    readonly List<string> _connected = new();
    readonly Dictionary<string, bool> _enabled = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _keyOf = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> _rankOf = new(StringComparer.Ordinal);
    readonly Dictionary<string, bool> _usedOf = new(StringComparer.Ordinal);
    readonly Dictionary<string, double> _arrivedAt = new(StringComparer.Ordinal);
    readonly HashSet<string> _userTouched = new(StringComparer.Ordinal);
    readonly HashSet<string> _userOff = new(StringComparer.Ordinal);
    readonly HashSet<string> _overrides = new(StringComparer.Ordinal);
    readonly Dictionary<string, (bool On, bool UserOff, bool Override, double At)> _dropped = new(StringComparer.Ordinal);
    string? _primaryKey;
    string? _rememberedKey;
    double _electedAt = -1000;
    double _lastDepartureAt = -1000;

    public IReadOnlyList<string> Connected { get { lock (_gate) return _connected.ToArray(); } }
    public bool AnyEnabled { get { lock (_gate) return _connected.Any(Flag); } }
    public bool AnyOverride { get { lock (_gate) return _overrides.Count > 0; } }
    public string? PrimaryId { get { lock (_gate) return Primary(); } }

    public bool IsPrimary(string? id)
    {
        lock (_gate) return id != null && _primaryKey != null && _keyOf.TryGetValue(id, out var k) && k == _primaryKey;
    }

    /// <summary>1 for the primary, then 2, 3, … in connection order; null when not connected.</summary>
    public int? SeatNumber(string? id)
    {
        lock (_gate)
        {
            if (id == null || !_connected.Contains(id)) return null;
            string? primary = Primary();
            if (id == primary) return 1;
            int n = primary == null ? 1 : 2;
            foreach (var other in _connected)
            {
                if (other == primary) continue;
                if (other == id) return n;
                n++;
            }
            return null;
        }
    }

    /// <summary>Plain ids: the id is the stable key and every pad has rank 0.</summary>
    public void Sync(IReadOnlyList<string> ids, double now = 0) =>
        Sync(ids.Select(id => new SeatPad(id, id, 0)).ToList(), now);

    public void Sync(IReadOnlyList<SeatPad> pads, double now)
    {
        lock (_gate) SyncCore(pads, now);
    }

    void SyncCore(IReadOnlyList<SeatPad> pads, double now)
    {
        var next = new List<SeatPad>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keyCount = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in pads)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || !seen.Add(p.Id)) continue;
            string key = string.IsNullOrEmpty(p.StableKey) ? p.Id : p.StableKey;
            int n = keyCount.GetValueOrDefault(key) + 1;
            keyCount[key] = n;
            if (n > 1) key += "#" + n;
            next.Add(p with { StableKey = key });
        }

        foreach (var k in _dropped.Where(d => now - d.Value.At > ReconnectGraceSeconds).Select(d => d.Key).ToList())
            _dropped.Remove(k);

        var nextIds = new HashSet<string>(next.Select(p => p.Id), StringComparer.Ordinal);
        var departed = _connected.Where(id => !nextIds.Contains(id)).ToList();
        var arrivals = next.Where(p => !_enabled.ContainsKey(p.Id)).ToList();
        bool wasEmpty = _connected.Count == 0;
        var events = new HashSet<string>(StringComparer.Ordinal);

        if (departed.Count > 0 && departed.Count == _connected.Count && arrivals.Count == departed.Count
            && arrivals.All(a => !_dropped.ContainsKey(a.StableKey) && a.StableKey != _primaryKey))
        {
            // Every pad was replaced in one step: the same pads under new ids (e.g. HID to XInput).
            var ordered = arrivals.Select((p, i) => (p, i)).OrderByDescending(t => t.p.Rank).ThenBy(t => t.i).Select(t => t.p).ToList();
            var oldOrder = departed.OrderBy(id => IsPrimaryCore(id) ? 0 : 1).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                string old = oldOrder[i];
                var nw = ordered[i];
                _enabled[nw.Id] = Flag(old);
                if (_userOff.Contains(old)) _userOff.Add(nw.Id);
                if (_userTouched.Contains(old)) _userTouched.Add(nw.Id);
                if (_overrides.Contains(old)) _overrides.Add(nw.Id);
                if (_keyOf.TryGetValue(old, out var oldKey) && oldKey == _primaryKey) _primaryKey = nw.StableKey;
                _keyOf[nw.Id] = nw.StableKey;
                _rankOf[nw.Id] = nw.Rank;
                _usedOf[nw.Id] = nw.Used;
                _arrivedAt[nw.Id] = _arrivedAt.TryGetValue(old, out var at) ? at : now;
            }
            foreach (var old in departed) Forget(old);
            _connected.Clear();
            _connected.AddRange(next.Select(p => p.Id));
            Evaluate(now, events);
            return;
        }

        foreach (var id in departed)
        {
            if (_keyOf.TryGetValue(id, out var key))
                _dropped[key] = (Flag(id), _userOff.Contains(id), _overrides.Contains(id), now);
            Forget(id);
            _lastDepartureAt = now;
        }

        // Identity / capability refinements for pads that stay connected.
        foreach (var p in next)
        {
            if (!_enabled.ContainsKey(p.Id)) continue;
            if (!_keyOf.TryGetValue(p.Id, out var oldKey) || oldKey != p.StableKey)
            {
                _keyOf[p.Id] = p.StableKey;
                if (oldKey != null && oldKey == _primaryKey)
                    _primaryKey = p.StableKey;
                else if (!_userTouched.Contains(p.Id))
                {
                    if (_dropped.Remove(p.StableKey, out var d)) Restore(p.Id, d);
                    else if (p.StableKey == _primaryKey) _enabled[p.Id] = true;
                    events.Add(p.Id);
                }
            }
            if (!_rankOf.TryGetValue(p.Id, out var r) || r != p.Rank) { _rankOf[p.Id] = p.Rank; events.Add(p.Id); }
            if (!_usedOf.TryGetValue(p.Id, out var u) || u != p.Used) { _usedOf[p.Id] = p.Used; events.Add(p.Id); }
        }

        bool primaryReturning = arrivals.Any(a => a.StableKey == _primaryKey);
        if (wasEmpty && arrivals.Count > 0 && !primaryReturning && _primaryKey != null)
        {
            // Everyone had left and the old primary is not among the newcomers: elect again,
            // but let the old primary take over if it shows up within the settle window.
            _rememberedKey = _primaryKey;
            _primaryKey = null;
        }

        foreach (var p in arrivals)
        {
            _keyOf[p.Id] = p.StableKey;
            _rankOf[p.Id] = p.Rank;
            _usedOf[p.Id] = p.Used;
            _arrivedAt[p.Id] = now;
            if (_dropped.Remove(p.StableKey, out var d)) Restore(p.Id, d);
            else _enabled[p.Id] = p.StableKey == _primaryKey;
            // Everyone had left (stream exit) and 1P is back: 1P always returns in mouse mode.
            if (wasEmpty && p.StableKey == _primaryKey)
            {
                _enabled[p.Id] = true;
                _userOff.Remove(p.Id);
                _overrides.Remove(p.Id);
            }
            events.Add(p.Id);
        }

        _connected.Clear();
        _connected.AddRange(next.Select(p => p.Id));
        Evaluate(now, events);
    }

    void Restore(string id, (bool On, bool UserOff, bool Override, double At) d)
    {
        _enabled[id] = d.On;
        if (d.UserOff) _userOff.Add(id);
        if (d.Override) _overrides.Add(id);
    }

    void Forget(string id)
    {
        _enabled.Remove(id);
        _keyOf.Remove(id);
        _rankOf.Remove(id);
        _usedOf.Remove(id);
        _arrivedAt.Remove(id);
        _userTouched.Remove(id);
        _userOff.Remove(id);
        _overrides.Remove(id);
    }

    /// <summary>
    /// A pad that has produced input always outranks one that has not (a stale / neutral-only
    /// virtual pad must never keep 1P from the live one), then remembered 1P, then Edge &gt; DualSense.
    /// </summary>
    int Score(string id)
    {
        int used = _usedOf.GetValueOrDefault(id) ? 8 : 0;
        int remembered = _rememberedKey != null && _keyOf.TryGetValue(id, out var k) && k == _rememberedKey ? 4 : 0;
        return used + remembered + _rankOf.GetValueOrDefault(id);
    }

    void Evaluate(double now, HashSet<string> events)
    {
        if (_primaryKey == null)
        {
            string? best = null;
            foreach (var id in _connected)
                if (_usedOf.GetValueOrDefault(id) && (best == null || Score(id) > Score(best))) best = id;
            if (best != null)
            {
                _primaryKey = _keyOf[best];
                _enabled[best] = true;
                _electedAt = now;
            }
        }
        else if (Primary() is string pid)
        {
            string? best = null;
            foreach (var c in _connected)
            {
                if (c == pid || !_usedOf.GetValueOrDefault(c) || _userTouched.Contains(c) || Score(c) <= Score(pid)) continue;
                if (best == null || Score(c) > Score(best)) best = c;
            }
            if (best != null)
            {
                bool took = false;
                if (now - _electedAt <= SettleSeconds && !_userTouched.Contains(pid))
                {
                    // Arrived together: hand 1P over completely.
                    _enabled[pid] = false;
                    _overrides.Remove(pid);
                    _enabled[best] = true;
                    took = true;
                }
                else if (events.Contains(best) && !_userOff.Contains(best))
                {
                    // Arrived later: 1P moves over, the current pad keeps its setting (additive).
                    _enabled[best] = true;
                    took = true;
                }
                if (took)
                {
                    _primaryKey = _keyOf[best];
                    if (_primaryKey == _rememberedKey) _rememberedKey = null;
                }
            }
        }

        if (_connected.Count == 1)
        {
            string only = _connected[0];
            if (!Flag(only) && !_userOff.Contains(only)
                && now - Math.Max(_arrivedAt.GetValueOrDefault(only, now), _lastDepartureAt) >= SettleSeconds)
                _enabled[only] = true;
        }
    }

    string? Primary() => _primaryKey == null ? null : _connected.FirstOrDefault(id => _keyOf.TryGetValue(id, out var k) && k == _primaryKey);

    bool IsPrimaryCore(string id) => _primaryKey != null && _keyOf.TryGetValue(id, out var k) && k == _primaryKey;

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
            _userTouched.Add(id);
            if (turnOn) _userOff.Remove(id);
            else if (!paused) _userOff.Add(id);
            return turnOn;
        }
    }

    /// <summary>Resume from the tray: every enabled pad comes back, or 1P (else the first) if all are off.</summary>
    public void Resume(bool stillPaused)
    {
        lock (_gate)
        {
            if (_connected.Count > 0 && !_connected.Any(Flag))
            {
                string id = Primary() ?? _connected[0];
                _enabled[id] = true;
                _userOff.Remove(id);
            }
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
    /// Legacy single-source rule (HID hides XInput once a HID pad sent input). The engine now
    /// reads both sources and drops XInput copies with <see cref="XInputMirrorFilter"/>.
    /// </summary>
    public static bool NeedsXInput(IReadOnlyList<PadSnapshot> hidPads) => !hidPads.Any(p => p.Used);

    /// <summary>
    /// A HID pad that has not reported for this long is checked for liveness. Real DualSenses report
    /// continuously; a streamed virtual pad that only reports on change is silent while idle. Such a
    /// pad keeps its seat as long as its handle is alive (<see cref="PadSnapshot.LinkAlive"/>), with
    /// its frozen input neutralized (<see cref="HidPadLiveness"/>); without a live handle a frozen
    /// snapshot from a dead stream must not keep 1P (or block XInput) forever.
    /// </summary>
    public const double HidStaleSeconds = 90;

    /// <summary>Silent for more than <see cref="HidStaleSeconds"/> and no live handle.</summary>
    public static bool IsStale(PadSnapshot hidPad, double now) =>
        HidPadLiveness.Classify(hidPad, now) == HidPadFreshness.Stale;

    /// <summary>2 = DualSense Edge, 1 = DualSense over HID, 0 = XInput / other.</summary>
    public static int SeatRank(PadSnapshot pad) => pad.IsDualSenseEdge ? 2 : pad.IsDualSense ? 1 : 0;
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

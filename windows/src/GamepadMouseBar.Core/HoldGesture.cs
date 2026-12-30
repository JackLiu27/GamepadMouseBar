namespace GamepadMouseBar.Core;

/// <summary>Hold thresholds shared with the macOS app (Sources/paddlehold.swift).</summary>
public static class PaddleHold
{
    /// <summary>Continuous hold that turns a Right Back Paddle press into a mode toggle (0.5 s).</summary>
    public const double ModeToggleSeconds = 0.5;
}

/// <summary>
/// Per-pad hold-to-fire gesture (anti-accidental-touch for the DualSense Edge Right Back Paddle).
/// Fires ONCE, the moment the button has been held continuously for <see cref="HoldSeconds"/>, while
/// it is still down. Staying down never fires again; it must be released and held again. A release
/// before the threshold does nothing. Same rules as <c>HoldGesture</c> in Sources/paddlehold.swift.
/// </summary>
public sealed class HoldGesture
{
    readonly Dictionary<string, double> _downAt = new(StringComparer.Ordinal);
    readonly HashSet<string> _spent = new(StringComparer.Ordinal);

    public HoldGesture(double holdSeconds = PaddleHold.ModeToggleSeconds) => HoldSeconds = holdSeconds;

    public double HoldSeconds { get; }

    /// <param name="blocked">Another feature owns the button right now (console open, a binding that is
    /// not a mode toggle, a press already down when tracking began): the whole press is spent.</param>
    /// <returns>True exactly once per press.</returns>
    public bool Update(string id, bool down, bool blocked, double now)
    {
        if (!down)
        {
            _downAt.Remove(id);
            _spent.Remove(id);
            return false;
        }
        _downAt.TryAdd(id, now);
        if (blocked) _spent.Add(id);
        if (_spent.Contains(id) || now - _downAt[id] < HoldSeconds) return false;
        _spent.Add(id);
        return true;
    }

    /// <summary>True while <paramref name="id"/> is down and its press has not fired or been spent.</summary>
    public bool IsPending(string id) => _downAt.ContainsKey(id) && !_spent.Contains(id);

    public void KeepOnly(IReadOnlyCollection<string> liveIds)
    {
        foreach (var id in _downAt.Keys.Where(id => !liveIds.Contains(id)).ToList())
        {
            _downAt.Remove(id);
            _spent.Remove(id);
        }
        _spent.RemoveWhere(id => !liveIds.Contains(id));
    }
}

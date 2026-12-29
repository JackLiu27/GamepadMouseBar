namespace GamepadMouseBar.Core;

public enum OptionsPress { None, Short, Long }

/// <summary>
/// Per-pad Options press. Long fires once while held, short fires on release.
/// Tracked for every connected pad, so a pad whose mouse mode is off can still turn it on.
/// </summary>
public sealed class OptionsGesture
{
    readonly Dictionary<string, double> _downAt = new(StringComparer.Ordinal);
    readonly HashSet<string> _spent = new(StringComparer.Ordinal);

    /// <param name="blocked">True while another feature owns the button; the whole press is then ignored.</param>
    public OptionsPress Update(string id, bool down, bool blocked, double now, double holdSeconds)
    {
        if (!down)
        {
            bool pressed = _downAt.Remove(id);
            bool spent = _spent.Remove(id);
            return pressed && !spent && !blocked ? OptionsPress.Short : OptionsPress.None;
        }
        _downAt.TryAdd(id, now);
        if (blocked) _spent.Add(id);
        if (_spent.Contains(id) || now - _downAt[id] < holdSeconds) return OptionsPress.None;
        _spent.Add(id);
        return OptionsPress.Long;
    }

    public void KeepOnly(IReadOnlyCollection<string> liveIds)
    {
        foreach (var id in _downAt.Keys.Where(id => !liveIds.Contains(id)).ToList())
        {
            _downAt.Remove(id);
            _spent.Remove(id);
        }
    }
}

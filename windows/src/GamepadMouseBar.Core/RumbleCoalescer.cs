namespace GamepadMouseBar.Core;

/// <summary>Generations of the pads one rumble request was started on.</summary>
public sealed class RumbleToken
{
    internal RumbleToken(Dictionary<string, long> generations) => Generations = generations;
    internal Dictionary<string, long> Generations { get; }
    public IReadOnlyCollection<string> Targets => Generations.Keys;
}

/// <summary>
/// "Latest wins" rumble: every request bumps a per-pad generation, and a pattern that is no longer
/// current on a pad stops writing to it at its next step. Clicks closer than
/// <see cref="ClickMinGap"/> on the same pad are dropped, so key repeat or a bouncing touchpad
/// click cannot queue up into continuous vibration. Thread-safe.
/// Same rules as the macOS RumbleCoalescer (Sources/padlogic.swift).
/// </summary>
public sealed class RumbleCoalescer
{
    public const double ClickMinGap = 0.040;

    readonly object _gate = new();
    readonly Dictionary<string, long> _generations = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, double> _lastClick = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns null when nothing is left to play (no targets, or every target throttled).</summary>
    public RumbleToken? Begin(IEnumerable<string> targets, bool isClick, double now)
    {
        lock (_gate)
        {
            var gens = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets)
            {
                if (string.IsNullOrEmpty(t) || gens.ContainsKey(t)) continue;
                if (isClick)
                {
                    if (_lastClick.TryGetValue(t, out double last) && now - last < ClickMinGap) continue;
                    _lastClick[t] = now;
                }
                long g = _generations.GetValueOrDefault(t) + 1;
                _generations[t] = g;
                gens[t] = g;
            }
            return gens.Count == 0 ? null : new RumbleToken(gens);
        }
    }

    /// <summary>The token's targets that no newer request has taken over.</summary>
    public List<string> Current(RumbleToken token)
    {
        lock (_gate)
            return token.Generations.Where(kv => _generations.GetValueOrDefault(kv.Key) == kv.Value).Select(kv => kv.Key).ToList();
    }

    public bool IsCurrent(RumbleToken token) => Current(token).Count > 0;

    public void Cancel(string target)
    {
        lock (_gate) _generations[target] = _generations.GetValueOrDefault(target) + 1;
    }
}

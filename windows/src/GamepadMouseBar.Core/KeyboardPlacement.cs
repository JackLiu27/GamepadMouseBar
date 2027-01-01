namespace GamepadMouseBar.Core;

// On-screen keyboard vs. Windows 11 shell flyouts (Start, Search, notification center, quick
// settings). Pure geometry + hysteresis; the Win32 side (finding the flyouts, moving the window)
// is windows/src/GamepadMouseBar/ShellFlyouts.cs and KeyboardForm.cs.
//
// Why move instead of "stay on top": Start and Search live in immersive Z-order bands above every
// normal WS_EX_TOPMOST window (ZBID_DESKTOP). Only uiAccess apps (signed + installed under
// Program Files) or Microsoft-signed callers of the undocumented band APIs can be drawn above them.
// GamepadMouseBar is an unsigned per-user install, so the keyboard cannot win the Z-order; it can
// only stay out of the flyout's way. That is also what the system touch keyboard and every
// well-behaved floating panel do: never occlude and never be occluded.
//
// Placement rule (KeyboardPlacement.Decide):
//   1. The home rectangle (where the keyboard is without flyouts: bottom / top center, the R3-flipped
//      spot or where the user dragged it) is used unless a flyout overlaps it.
//   2. Otherwise the keyboard goes to the LARGEST scale (100 % down to MinScale in ScaleStep steps)
//      at which some position inside the work area keeps Gap px away from every flyout. Among the
//      positions at that scale: one that does not cover the caret / pointer anchor wins, then the
//      one closest to home (so it hugs the flyout: right above the Start / Search panel, whose
//      search box stays visible just below the keyboard).
//   3. Nothing fits even at MinScale: MinScale at the position with the least overlap (closest to
//      home on ties), i.e. as much of the keyboard as possible stays visible.
//
// Hysteresis (KeyboardOcclusionAvoider):
//   - a flyout overlapping home moves the keyboard at once (the flyout is already covering it);
//   - while avoiding, the keyboard stays where it is as long as that spot is clear (flyout resizes,
//     a second flyout elsewhere, the Phone Link panel closing: no movement, no oscillation); only a
//     flyout that now covers the avoiding spot moves it again (Reflowed);
//   - home comes back only after it has been clear for RestoreDelaySeconds in a row, so switching
//     Start -> Search (one closes, the other opens) does not bounce the keyboard home and back.
//   - The user drags it while avoiding: the drop spot is kept as the avoiding spot (and moved again
//     only if a flyout covers it); the drop spot also becomes home, so the keyboard returns there at
//     full size once the flyouts close. R3 (Flip) changes home and re-decides at once.

/// <summary>Screen rectangle in physical pixels (the app is per-monitor DPI aware V2).</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public double CenterX => X + Width / 2.0;
    public double CenterY => Y + Height / 2.0;
    public long Area => IsEmpty ? 0 : (long)Width * Height;

    public static PixelRect FromLtrb(int left, int top, int right, int bottom) => new(left, top, right - left, bottom - top);

    public PixelRect Inflate(int d) => new(X - d, Y - d, Width + 2 * d, Height + 2 * d);

    public PixelRect Intersect(PixelRect o)
    {
        int l = Math.Max(X, o.X), t = Math.Max(Y, o.Y), r = Math.Min(Right, o.Right), b = Math.Min(Bottom, o.Bottom);
        return r > l && b > t ? FromLtrb(l, t, r, b) : default;
    }

    /// <summary>Strict overlap (touching edges do not count).</summary>
    public bool Intersects(PixelRect o) => !IsEmpty && !o.IsEmpty && X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;

    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;

    public bool ContainsRect(PixelRect o) => o.X >= X && o.Y >= Y && o.Right <= Right && o.Bottom <= Bottom;

    public override string ToString() => $"{X},{Y} {Width}x{Height}";
}

/// <param name="WorkArea">Work area of the keyboard's monitor (px).</param>
/// <param name="BaseWidth">Keyboard size at 100 %.</param>
/// <param name="BaseHeight">Keyboard size at 100 %.</param>
/// <param name="Home">Where the keyboard is without flyouts (base size).</param>
/// <param name="Obstacles">Shown shell flyouts (any monitor; clipped to the work area here).</param>
/// <param name="Anchor">Caret / pointer position the keyboard should not cover (soft preference), if known.</param>
/// <param name="Margin">Distance kept from the work-area edges (px).</param>
/// <param name="Gap">Distance kept from every flyout (px).</param>
public readonly record struct KeyboardPlacementInput(
    PixelRect WorkArea,
    int BaseWidth,
    int BaseHeight,
    PixelRect Home,
    IReadOnlyList<PixelRect> Obstacles,
    (int X, int Y)? Anchor,
    int Margin,
    int Gap);

public enum KeyboardPlacementKind
{
    /// <summary>At home, full size: no flyout overlaps it.</summary>
    Home,
    /// <summary>Moved / scaled so it is fully clear of every flyout.</summary>
    Clear,
    /// <summary>No clear spot even at MinScale: the position with the least overlap.</summary>
    LeastOverlap,
}

public readonly record struct KeyboardPlacementResult(PixelRect Rect, double Scale, KeyboardPlacementKind Kind, long OverlapArea);

public static class KeyboardPlacement
{
    /// <summary>Smallest keyboard scale used to stay clear (keys are still ~35 px wide at 1080p).</summary>
    public const double MinScale = 0.5;
    public const double ScaleStep = 0.02;
    /// <summary>Radius around the anchor the keyboard should not cover (px at 100 %).</summary>
    public const int AnchorRadius = 40;

    /// <summary>Obstacles clipped to the work area (flyouts on other monitors vanish here).</summary>
    public static List<PixelRect> ClipObstacles(PixelRect workArea, IEnumerable<PixelRect> obstacles)
    {
        var list = new List<PixelRect>();
        foreach (var o in obstacles)
        {
            var c = o.Intersect(workArea);
            if (!c.IsEmpty) list.Add(c);
        }
        return list;
    }

    /// <summary>Total area of <paramref name="rect"/> covered by the obstacles (overlaps between obstacles counted once per obstacle; obstacles rarely overlap each other).</summary>
    public static long OverlapArea(PixelRect rect, IReadOnlyList<PixelRect> obstacles)
    {
        long sum = 0;
        foreach (var o in obstacles) sum += rect.Intersect(o).Area;
        return sum;
    }

    public static bool IsOccluded(PixelRect rect, IReadOnlyList<PixelRect> obstacles)
    {
        foreach (var o in obstacles) if (rect.Intersects(o)) return true;
        return false;
    }

    /// <summary>Keeps <paramref name="gap"/> px from every obstacle (and does not overlap any).</summary>
    public static bool IsClear(PixelRect rect, IReadOnlyList<PixelRect> obstacles, int gap)
    {
        var grown = rect.Inflate(Math.Max(0, gap));
        foreach (var o in obstacles) if (grown.Intersects(o)) return false;
        return true;
    }

    public static KeyboardPlacementResult Decide(KeyboardPlacementInput input)
    {
        var wa = input.WorkArea;
        var obstacles = ClipObstacles(wa, input.Obstacles);
        var home = input.Home;
        if (!IsOccluded(home, obstacles))
            return new KeyboardPlacementResult(home, 1.0, KeyboardPlacementKind.Home, 0);

        int steps = (int)Math.Round((1.0 - MinScale) / ScaleStep);
        for (int i = 0; i <= steps; i++)
        {
            double scale = Math.Round(1.0 - i * ScaleStep, 4);
            var best = BestAtScale(input, obstacles, scale, requireClear: true);
            if (best is PixelRect r) return new KeyboardPlacementResult(r, scale, KeyboardPlacementKind.Clear, 0);
        }

        var fallback = BestAtScale(input, obstacles, MinScale, requireClear: false)
            ?? ClampInto(new PixelRect(home.X, home.Y, Scaled(input.BaseWidth, MinScale), Scaled(input.BaseHeight, MinScale)), wa, input.Margin);
        return new KeyboardPlacementResult(fallback, MinScale, KeyboardPlacementKind.LeastOverlap, OverlapArea(fallback, obstacles));
    }

    static int Scaled(int v, double scale) => Math.Max(1, (int)Math.Round(v * scale));

    static PixelRect? BestAtScale(KeyboardPlacementInput input, List<PixelRect> obstacles, double scale, bool requireClear)
    {
        var wa = input.WorkArea;
        int w = Scaled(input.BaseWidth, scale), h = Scaled(input.BaseHeight, scale);
        int m = Math.Max(0, input.Margin), gap = Math.Max(0, input.Gap);
        int minX = wa.X + m, maxX = wa.Right - m - w, minY = wa.Y + m, maxY = wa.Bottom - m - h;
        if (maxX < minX || maxY < minY)
        {
            // Not even the margins fit: allow the margins to shrink (tiny work areas).
            minX = wa.X; maxX = wa.Right - w; minY = wa.Y; maxY = wa.Bottom - h;
            if (maxX < minX || maxY < minY) return null;
        }

        var home = input.Home;
        // Home scaled around its own center, so "closest to home" compares like with like.
        double homeCx = home.CenterX, homeCy = home.CenterY;
        var xs = new List<int> { home.X, (int)Math.Round(homeCx - w / 2.0), wa.X + (wa.Width - w) / 2, minX, maxX };
        var ys = new List<int> { home.Y, (int)Math.Round(homeCy - h / 2.0), minY, maxY };
        foreach (var o in obstacles)
        {
            xs.Add(o.X - gap - w);
            xs.Add(o.Right + gap);
            xs.Add((int)Math.Round(o.CenterX - w / 2.0));
            ys.Add(o.Y - gap - h);
            ys.Add(o.Bottom + gap);
        }

        PixelRect? best = null;
        (int AnchorHit, long Overlap, double Dist) bestKey = (int.MaxValue, long.MaxValue, double.MaxValue);
        var seen = new HashSet<(int, int)>();
        foreach (int x0 in xs)
        {
            int x = Math.Clamp(x0, minX, maxX);
            foreach (int y0 in ys)
            {
                int y = Math.Clamp(y0, minY, maxY);
                if (!seen.Add((x, y))) continue;
                var r = new PixelRect(x, y, w, h);
                long overlap = 0;
                if (requireClear)
                {
                    if (!IsClear(r, obstacles, gap)) continue;
                }
                else overlap = OverlapArea(r, obstacles);
                int anchorHit = input.Anchor is (int ax, int ay) && r.Inflate(AnchorRadius).Contains(ax, ay) ? 1 : 0;
                double dx = r.CenterX - homeCx, dy = r.CenterY - homeCy;
                // Clear spots: not covering the anchor first, then closest to home. Fallback: least
                // overlap first (as much keyboard visible as possible), then the anchor, then distance.
                var key = requireClear ? (anchorHit, 0L, dx * dx + dy * dy) : (0, overlap * 2 + anchorHit, dx * dx + dy * dy);
                if (Better(key, bestKey))
                {
                    bestKey = key;
                    best = r;
                }
            }
        }
        return best;
    }

    static bool Better((int A, long O, double D) k, (int A, long O, double D) best)
    {
        if (k.A != best.A) return k.A < best.A;
        if (k.O != best.O) return k.O < best.O;
        return k.D < best.D - 1e-9;
    }

    /// <summary>Moves <paramref name="r"/> inside the work area (keeping <paramref name="margin"/> where possible).</summary>
    public static PixelRect ClampInto(PixelRect r, PixelRect wa, int margin)
    {
        int m = Math.Max(0, margin);
        int minX = wa.X + m, maxX = wa.Right - m - r.Width, minY = wa.Y + m, maxY = wa.Bottom - m - r.Height;
        if (maxX < minX) { minX = wa.X; maxX = Math.Max(wa.X, wa.Right - r.Width); }
        if (maxY < minY) { minY = wa.Y; maxY = Math.Max(wa.Y, wa.Bottom - r.Height); }
        return r with { X = Math.Clamp(r.X, minX, maxX), Y = Math.Clamp(r.Y, minY, maxY) };
    }
}

public enum KeyboardAvoidEvent
{
    None,
    /// <summary>A flyout started covering home: the keyboard moved out of its way.</summary>
    Moved,
    /// <summary>While avoiding, a flyout covered the avoiding spot: moved again.</summary>
    Reflowed,
    /// <summary>The flyouts are gone (or no longer overlap home): back home at full size.</summary>
    Restored,
}

public readonly record struct KeyboardAvoidStep(PixelRect Rect, double Scale, KeyboardPlacementKind Kind, KeyboardAvoidEvent Event);

/// <summary>
/// Hysteresis around <see cref="KeyboardPlacement.Decide"/>; one instance per keyboard window, UI
/// thread only. Feed it every poll (~200 ms) while the keyboard is visible.
/// </summary>
public sealed class KeyboardOcclusionAvoider
{
    /// <summary>Home must be clear this long before the keyboard goes back (Start -> Search switch).</summary>
    public const double RestoreDelaySeconds = 0.3;

    PixelRect? _avoid;
    double _avoidScale = 1.0;
    KeyboardPlacementKind _avoidKind = KeyboardPlacementKind.Home;
    double? _clearSince;

    public bool Avoiding => _avoid != null;
    public PixelRect? AvoidRect => _avoid;

    /// <summary>Forget the avoiding state (keyboard hidden, home flipped): the next Update decides afresh.</summary>
    public void Reset()
    {
        _avoid = null;
        _avoidScale = 1.0;
        _avoidKind = KeyboardPlacementKind.Home;
        _clearSince = null;
    }

    /// <summary>
    /// The user dropped the keyboard at <paramref name="rect"/> (its current, possibly scaled size).
    /// While avoiding, that spot becomes the avoiding spot (moved again only if a flyout covers it).
    /// Not avoiding: nothing to do (the caller updates home).
    /// </summary>
    public void UserPlaced(PixelRect rect)
    {
        if (_avoid == null) return;
        _avoid = rect;
        _avoidKind = KeyboardPlacementKind.Clear;
        _clearSince = null;
    }

    public KeyboardAvoidStep Update(KeyboardPlacementInput input, double now)
    {
        var obstacles = KeyboardPlacement.ClipObstacles(input.WorkArea, input.Obstacles);
        bool homeOccluded = KeyboardPlacement.IsOccluded(input.Home, obstacles);

        if (_avoid is not PixelRect current)
        {
            if (!homeOccluded) return new KeyboardAvoidStep(input.Home, 1.0, KeyboardPlacementKind.Home, KeyboardAvoidEvent.None);
            var d = KeyboardPlacement.Decide(input);
            _avoid = d.Rect;
            _avoidScale = d.Scale;
            _avoidKind = d.Kind;
            _clearSince = null;
            return new KeyboardAvoidStep(d.Rect, d.Scale, d.Kind, KeyboardAvoidEvent.Moved);
        }

        if (!homeOccluded)
        {
            _clearSince ??= now;
            if (now - _clearSince.Value >= RestoreDelaySeconds - 1e-9)
            {
                Reset();
                return new KeyboardAvoidStep(input.Home, 1.0, KeyboardPlacementKind.Home, KeyboardAvoidEvent.Restored);
            }
            return new KeyboardAvoidStep(current, _avoidScale, _avoidKind, KeyboardAvoidEvent.None);
        }

        _clearSince = null;
        // Still avoiding and the current spot is still clear: stay put, never chase a slightly better
        // spot. A least-overlap fallback moves only when a fully clear spot appears or its own spot
        // became worse than the best one.
        bool inside = input.WorkArea.ContainsRect(current);
        if (_avoidKind != KeyboardPlacementKind.LeastOverlap && inside && !KeyboardPlacement.IsOccluded(current, obstacles))
            return new KeyboardAvoidStep(current, _avoidScale, _avoidKind, KeyboardAvoidEvent.None);

        var next = KeyboardPlacement.Decide(input);
        if (_avoidKind == KeyboardPlacementKind.LeastOverlap && inside && next.Kind != KeyboardPlacementKind.Clear
            && KeyboardPlacement.OverlapArea(current, obstacles) <= next.OverlapArea)
            return new KeyboardAvoidStep(current, _avoidScale, _avoidKind, KeyboardAvoidEvent.None);

        _avoid = next.Rect;
        _avoidScale = next.Scale;
        _avoidKind = next.Kind;
        return new KeyboardAvoidStep(next.Rect, next.Scale, next.Kind,
            next.Rect == current ? KeyboardAvoidEvent.None : KeyboardAvoidEvent.Reflowed);
    }
}

/// <summary>Which top-level windows are Windows shell flyouts drawn above normal topmost windows.</summary>
public static class ShellFlyoutPolicy
{
    /// <summary>
    /// Processes that host the immersive shell flyouts: Start (StartMenuExperienceHost), Search
    /// (SearchHost on Windows 11, SearchApp / SearchUI on Windows 10), notification center /
    /// calendar / quick settings / volume / network flyouts (ShellExperienceHost; ShellHost on
    /// Windows 11 24H2+). TextInputHost (touch keyboard, emoji panel, IME candidates) is NOT here:
    /// the keyboard must never jump away from the IME candidate list while typing.
    /// </summary>
    public static readonly IReadOnlyList<string> HostProcesses = new[]
    {
        "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI", "ShellExperienceHost", "ShellHost",
    };

    /// <summary>Windows smaller than this (either side, px at 100 %) are helper slivers, not flyouts.</summary>
    public const int MinSidePx = 48;
    /// <summary>A "flyout" covering at least this share of its monitor is a transparent host, not a panel.</summary>
    public const double MaxMonitorShare = 0.97;

    public static bool IsHostProcess(string? processName)
    {
        if (string.IsNullOrEmpty(processName)) return false;
        string name = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? processName[..^4] : processName;
        foreach (var p in HostProcesses) if (string.Equals(p, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <param name="cloaked">DWMWA_CLOAKED (0 = not cloaked). Closed Start / Search windows stay alive,
    /// "visible" and cloaked, so IsWindowVisible alone is not enough.</param>
    /// <param name="cloakQueryOk">DwmGetWindowAttribute succeeded (unknown = not a flyout: fail safe, never move for a maybe).</param>
    /// <param name="dpiScale">Monitor DPI / 96.</param>
    public static bool IsShownFlyout(bool isWindowVisible, bool isIconic, bool cloakQueryOk, int cloaked,
        PixelRect bounds, PixelRect monitor, double dpiScale)
    {
        if (!isWindowVisible || isIconic || !cloakQueryOk || cloaked != 0) return false;
        int min = (int)Math.Round(MinSidePx * Math.Max(1.0, dpiScale));
        if (bounds.Width < min || bounds.Height < min) return false;
        var onMonitor = bounds.Intersect(monitor);
        if (onMonitor.IsEmpty) return false;
        if (monitor.Area > 0 && onMonitor.Area >= monitor.Area * MaxMonitorShare) return false;
        return true;
    }
}

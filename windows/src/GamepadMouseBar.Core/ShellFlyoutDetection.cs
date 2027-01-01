using System.Globalization;
using System.Text;

namespace GamepadMouseBar.Core;

// Which shell windows are open Start / Search / notification flyouts, and where their VISIBLE panel
// is. Pure; the Win32 / UI Automation reads are windows/src/GamepadMouseBar/ShellFlyouts.cs.
//
// Why PR #23's probe never fired on JackPC (Windows 11 build 26300, 4K at 200 %): it only accepted
// a host window whose own rectangle was panel-sized (ShellFlyoutPolicy.IsShownFlyout rejects
// anything covering >= 97 % of the monitor as "a transparent host"). The Start / Search hosts on
// current builds create their window lazily when opened (none exists while closed) and render the
// XAML panel inside a transparent CoreWindow that spans the monitor, or the work area (3840x2064 =
// 95.6 % of the monitor, which slipped past the 97 % rule and would have been taken as a panel
// covering the whole work area). Either way the real panel rectangle is not the window rectangle.
// Only Moved / Reflowed was logged, so "detected nothing" and "rejected everything" were
// indistinguishable in the log.
//
// Classification (ShellFlyoutPolicy.Classify), per top-level window of a watched process:
//   - input hosts (TextInputHost: touch keyboard, emoji panel, IME candidates): never a flyout;
//   - not a shell host process / hidden / minimized / cloak unknown / cloaked / tiny / off the
//     monitor: rejected, with the reason (for the diagnostic log);
//   - covering >= FrameWorkAreaShare of the work area or >= MaxMonitorShare of the monitor: a FRAME
//     (transparent host): the panel must be found inside it;
//   - anything else: a PANEL (its own rectangle is the obstacle).
// Frames (ShellFlyoutResolver.Resolve) are only trusted while their process owns the foreground
// window: Start, Search, notification center and quick settings are light-dismiss surfaces that
// take the foreground when they open and close when they lose it, so this never moves the keyboard
// for an idle transparent host. The panel inside a frame comes from UI Automation (bounding
// rectangles of the frame's elements, ShellPanelLocator.ChoosePanel: the largest element that is
// not itself frame-sized); until UI Automation answers (it runs on a background thread) or when it
// fails, Start / Search get an estimated panel (ShellPanelEstimate: Windows 11 Start size at the
// monitor's DPI, centered or left-aligned like the taskbar, just above the taskbar) rather than
// nothing. Other frames without a panel are rejected (logged).

/// <summary>What the probe read about one top-level window (physical pixels).</summary>
public readonly record struct ShellWindowFacts(
    long Hwnd,
    string Process,
    string ClassName,
    string Title,
    bool Visible,
    bool Iconic,
    bool CloakQueryOk,
    int Cloaked,
    PixelRect Bounds,
    bool ForegroundProcess);

public enum ShellWindowVerdict { Panel, Frame, Rejected }

public enum ShellRejectReason
{
    None,
    NotHostProcess,
    InputHost,
    NotVisible,
    Minimized,
    CloakUnknown,
    Cloaked,
    TooSmall,
    OffMonitor,
    /// <summary>A frame whose process does not own the foreground window (idle transparent host).</summary>
    FrameNotForeground,
    /// <summary>A foreground frame of a host that is not Start / Search, with no panel found inside.</summary>
    FrameNoPanel,
}

public readonly record struct ShellWindowClass(ShellWindowVerdict Verdict, ShellRejectReason Reason);

public enum ShellObstacleSource { Window, Automation, Estimate }

/// <summary>One watched window, what was decided and (if it is an obstacle) which rectangle is used.</summary>
public readonly record struct ShellCandidateReport(
    ShellWindowFacts Window,
    ShellWindowVerdict Verdict,
    ShellRejectReason Reason,
    PixelRect? Obstacle,
    ShellObstacleSource? Source);

public sealed record ShellFlyoutScan(IReadOnlyList<PixelRect> Obstacles, IReadOnlyList<ShellCandidateReport> Reports);

public static class ShellFlyoutClassifier
{
    /// <summary>
    /// Processes whose windows are never flyouts but are watched for the diagnostic log (so the log
    /// proves they were seen and excluded): touch keyboard / emoji / IME candidates.
    /// </summary>
    public static readonly IReadOnlyList<string> InputHostProcesses = new[] { "TextInputHost", "TabTip", "ctfmon" };

    /// <summary>Start and Search (one panel, same place and size on Windows 11; either host may show it).</summary>
    public static readonly IReadOnlyList<string> StartSearchProcesses = new[] { "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI" };

    /// <summary>A window covering at least this share of the work area is a transparent frame, not a panel.</summary>
    public const double FrameWorkAreaShare = 0.75;

    static string Bare(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    static bool In(IReadOnlyList<string> list, string? name)
    {
        string n = Bare(name);
        foreach (var p in list) if (string.Equals(p, n, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool IsInputHost(string? processName) => In(InputHostProcesses, processName);
    public static bool IsStartOrSearch(string? processName) => In(StartSearchProcesses, processName);

    /// <summary>Host processes plus input hosts: the probe reads these processes' windows.</summary>
    public static bool IsWatched(string? processName) => ShellFlyoutPolicy.IsHostProcess(processName) || IsInputHost(processName);

    public static ShellWindowClass Classify(ShellWindowFacts w, PixelRect monitor, PixelRect workArea, double dpiScale)
    {
        if (IsInputHost(w.Process)) return new(ShellWindowVerdict.Rejected, ShellRejectReason.InputHost);
        if (!ShellFlyoutPolicy.IsHostProcess(w.Process)) return new(ShellWindowVerdict.Rejected, ShellRejectReason.NotHostProcess);
        if (!w.Visible) return new(ShellWindowVerdict.Rejected, ShellRejectReason.NotVisible);
        if (w.Iconic) return new(ShellWindowVerdict.Rejected, ShellRejectReason.Minimized);
        if (!w.CloakQueryOk) return new(ShellWindowVerdict.Rejected, ShellRejectReason.CloakUnknown);
        if (w.Cloaked != 0) return new(ShellWindowVerdict.Rejected, ShellRejectReason.Cloaked);
        int min = (int)Math.Round(ShellFlyoutPolicy.MinSidePx * Math.Max(1.0, dpiScale));
        if (w.Bounds.Width < min || w.Bounds.Height < min) return new(ShellWindowVerdict.Rejected, ShellRejectReason.TooSmall);
        var onMonitor = w.Bounds.Intersect(monitor);
        if (onMonitor.IsEmpty) return new(ShellWindowVerdict.Rejected, ShellRejectReason.OffMonitor);
        if (IsFrameSized(onMonitor, monitor, workArea)) return new(ShellWindowVerdict.Frame, ShellRejectReason.None);
        return new(ShellWindowVerdict.Panel, ShellRejectReason.None);
    }

    /// <summary>Covers (nearly) the whole monitor or most of the work area: a transparent host, not a panel.</summary>
    public static bool IsFrameSized(PixelRect rect, PixelRect monitor, PixelRect workArea)
    {
        if (monitor.Area > 0 && rect.Intersect(monitor).Area >= monitor.Area * ShellFlyoutPolicy.MaxMonitorShare) return true;
        var wa = workArea.IsEmpty ? monitor : workArea;
        return wa.Area > 0 && rect.Intersect(wa).Area >= wa.Area * FrameWorkAreaShare;
    }
}

/// <summary>The visible panel inside a transparent frame, from UI Automation element rectangles.</summary>
public static class ShellPanelLocator
{
    /// <summary>A panel is at least this big (DIP) on each side; smaller elements are buttons / tiles.</summary>
    public const int MinPanelSideDip = 160;

    /// <summary>
    /// The largest element rectangle that is a plausible panel: at least MinPanelSideDip on each side,
    /// on the monitor, and not itself frame-sized (the frame / a transparent dismiss layer). Clipped to
    /// the monitor. Null when none qualifies.
    /// </summary>
    public static PixelRect? ChoosePanel(IEnumerable<PixelRect> elementRects, PixelRect monitor, PixelRect workArea, double dpiScale)
    {
        int min = (int)Math.Round(MinPanelSideDip * Math.Max(1.0, dpiScale));
        PixelRect? best = null;
        foreach (var r in elementRects)
        {
            var c = r.Intersect(monitor);
            if (c.IsEmpty || c.Width < min || c.Height < min) continue;
            if (ShellFlyoutClassifier.IsFrameSized(c, monitor, workArea)) continue;
            if (best is not PixelRect b || c.Area > b.Area) best = c;
        }
        return best;
    }

    public static bool IsPlausiblePanel(PixelRect rect, PixelRect monitor, PixelRect workArea, double dpiScale) =>
        ChoosePanel(new[] { rect }, monitor, workArea, dpiScale) != null;
}

/// <summary>Where Windows 11 draws Start / Search when their real rectangle is unknown.</summary>
public static class ShellPanelEstimate
{
    /// <summary>
    /// Windows 11 Start / Search panel size in DIP. Measured panels: 642 x 726 (22H2-24H2 Start),
    /// ~660 x 720 (current Start / Search, 1320 x 1440 px at 200 %); rounded up so the keyboard is
    /// never left under the edge of a slightly larger panel (a little too much room costs a few
    /// percent of keyboard size, too little leaves keys hidden).
    /// </summary>
    public const int WidthDip = 720;
    public const int HeightDip = 760;
    /// <summary>Gap between the panel and the taskbar / screen edge (DIP).</summary>
    public const int EdgeGapDip = 12;
    /// <summary>Taskbar height assumed when it auto-hides (the work area is the whole monitor).</summary>
    public const int AutoHideTaskbarDip = 48;

    public enum TaskbarEdge { Bottom, Top, Left, Right }

    public static TaskbarEdge EdgeOf(PixelRect monitor, PixelRect workArea)
    {
        if (workArea.IsEmpty) return TaskbarEdge.Bottom;
        if (workArea.Bottom < monitor.Bottom) return TaskbarEdge.Bottom;
        if (workArea.Y > monitor.Y) return TaskbarEdge.Top;
        if (workArea.X > monitor.X) return TaskbarEdge.Left;
        if (workArea.Right < monitor.Right) return TaskbarEdge.Right;
        return TaskbarEdge.Bottom;   // auto-hide: Windows 11 default position
    }

    /// <param name="leftAligned">Taskbar icons left-aligned (TaskbarAl = 0): Start opens at the left.</param>
    public static PixelRect StartPanel(PixelRect monitor, PixelRect workArea, double dpiScale, bool leftAligned)
    {
        double s = Math.Max(1.0, dpiScale);
        var wa = workArea.IsEmpty ? monitor : workArea;
        int gap = (int)Math.Round(EdgeGapDip * s);
        var edge = EdgeOf(monitor, wa);
        if (wa == monitor && edge == TaskbarEdge.Bottom)
            wa = wa with { Height = Math.Max(1, wa.Height - (int)Math.Round(AutoHideTaskbarDip * s)) };
        int w = Math.Min((int)Math.Round(WidthDip * s), Math.Max(1, wa.Width - 2 * gap));
        int h = Math.Min((int)Math.Round(HeightDip * s), Math.Max(1, wa.Height - 2 * gap));
        int x = leftAligned ? wa.X + gap : wa.X + (wa.Width - w) / 2;
        int y = wa.Bottom - gap - h;
        switch (edge)
        {
            case TaskbarEdge.Top: y = wa.Y + gap; break;
            case TaskbarEdge.Left: x = wa.X + gap; y = wa.Bottom - gap - h; break;
            case TaskbarEdge.Right: x = wa.Right - gap - w; y = wa.Bottom - gap - h; break;
        }
        return new PixelRect(x, y, w, h);
    }
}

public static class ShellFlyoutResolver
{
    /// <param name="automationPanel">Cached UI Automation panel rectangle of a frame (by hwnd), or null (not known yet / failed).</param>
    /// <param name="leftAligned">Taskbar left-aligned (for the Start estimate).</param>
    public static ShellFlyoutScan Resolve(IReadOnlyList<ShellWindowFacts> windows, PixelRect monitor, PixelRect workArea,
        double dpiScale, Func<long, PixelRect?> automationPanel, bool leftAligned)
    {
        var obstacles = new List<PixelRect>();
        var reports = new List<ShellCandidateReport>(windows.Count);
        bool estimated = false;
        foreach (var w in windows)
        {
            var c = ShellFlyoutClassifier.Classify(w, monitor, workArea, dpiScale);
            switch (c.Verdict)
            {
                case ShellWindowVerdict.Panel:
                {
                    var r = w.Bounds.Intersect(monitor);
                    Add(obstacles, r);
                    reports.Add(new(w, c.Verdict, ShellRejectReason.None, r, ShellObstacleSource.Window));
                    break;
                }
                case ShellWindowVerdict.Frame:
                {
                    if (!w.ForegroundProcess)
                    {
                        reports.Add(new(w, ShellWindowVerdict.Rejected, ShellRejectReason.FrameNotForeground, null, null));
                        break;
                    }
                    var panel = automationPanel(w.Hwnd);
                    if (panel is PixelRect p && ShellPanelLocator.IsPlausiblePanel(p, monitor, workArea, dpiScale))
                    {
                        var r = p.Intersect(monitor);
                        Add(obstacles, r);
                        reports.Add(new(w, c.Verdict, ShellRejectReason.None, r, ShellObstacleSource.Automation));
                    }
                    else if (ShellFlyoutClassifier.IsStartOrSearch(w.Process))
                    {
                        var r = ShellPanelEstimate.StartPanel(monitor, workArea, dpiScale, leftAligned);
                        if (!estimated) Add(obstacles, r);   // one Start / Search panel, however many frames
                        estimated = true;
                        reports.Add(new(w, c.Verdict, ShellRejectReason.None, r, ShellObstacleSource.Estimate));
                    }
                    else
                    {
                        reports.Add(new(w, ShellWindowVerdict.Rejected, ShellRejectReason.FrameNoPanel, null, null));
                    }
                    break;
                }
                default:
                    reports.Add(new(w, c.Verdict, c.Reason, null, null));
                    break;
            }
        }
        return new ShellFlyoutScan(obstacles, reports);
    }

    static void Add(List<PixelRect> list, PixelRect r)
    {
        if (!r.IsEmpty && !list.Contains(r)) list.Add(r);
    }

    /// <summary>Frames that need a UI Automation lookup (shown, foreground): the probe asks for these.</summary>
    public static IEnumerable<ShellWindowFacts> FramesNeedingPanel(IReadOnlyList<ShellWindowFacts> windows, PixelRect monitor, PixelRect workArea, double dpiScale)
    {
        foreach (var w in windows)
            if (w.ForegroundProcess && ShellFlyoutClassifier.Classify(w, monitor, workArea, dpiScale).Verdict == ShellWindowVerdict.Frame)
                yield return w;
    }
}

/// <summary>Diagnostic log lines for the flyout scan (what was found, what was rejected and why).</summary>
public static class ShellFlyoutDiagnostics
{
    public static string Describe(ShellCandidateReport r)
    {
        var w = r.Window;
        var sb = new StringBuilder();
        sb.Append(w.Process).Append(" [").Append(w.ClassName).Append(']');
        if (!string.IsNullOrEmpty(w.Title)) sb.Append(" \"").Append(Clip(w.Title, 40)).Append('"');
        sb.Append(' ').Append(w.Bounds)
          .Append(" vis=").Append(w.Visible ? 1 : 0)
          .Append(" cloak=").Append(w.CloakQueryOk ? w.Cloaked.ToString(CultureInfo.InvariantCulture) : "?")
          .Append(w.Iconic ? " min" : "")
          .Append(w.ForegroundProcess ? " fg" : "")
          .Append(" -> ");
        if (r.Obstacle is PixelRect o)
            sb.Append(r.Verdict == ShellWindowVerdict.Frame ? "frame, panel " : "panel ").Append(o)
              .Append(" (").Append(SourceText(r.Source)).Append(')');
        else
            sb.Append("rejected: ").Append(ReasonText(r.Reason));
        return sb.ToString();
    }

    public static string SourceText(ShellObstacleSource? s) => s switch
    {
        ShellObstacleSource.Window => "window",
        ShellObstacleSource.Automation => "ui automation",
        ShellObstacleSource.Estimate => "estimated Start/Search panel",
        _ => "-",
    };

    public static string ReasonText(ShellRejectReason r) => r switch
    {
        ShellRejectReason.NotHostProcess => "not a shell flyout host",
        ShellRejectReason.InputHost => "input host (touch keyboard / IME), never a flyout",
        ShellRejectReason.NotVisible => "not visible",
        ShellRejectReason.Minimized => "minimized",
        ShellRejectReason.CloakUnknown => "cloak state unknown",
        ShellRejectReason.Cloaked => "cloaked (closed)",
        ShellRejectReason.TooSmall => "too small",
        ShellRejectReason.OffMonitor => "not on the keyboard's monitor",
        ShellRejectReason.FrameNotForeground => "transparent frame, not in the foreground (idle host)",
        ShellRejectReason.FrameNoPanel => "transparent frame, no panel found",
        _ => "-",
    };

    /// <summary>Changes when the detected set or a rejection changes (bounds rounded to 16 px so a
    /// sub-pixel animation step is not a change).</summary>
    public static string Signature(IReadOnlyList<ShellCandidateReport> reports)
    {
        var parts = new List<string>(reports.Count);
        foreach (var r in reports)
        {
            var w = r.Window;
            string rect = r.Obstacle is PixelRect o ? Round(o) : "-";
            parts.Add(w.Hwnd.ToString("x", CultureInfo.InvariantCulture) + "|" + w.Process + "|" + r.Verdict + "|" + r.Reason + "|" + r.Source + "|" + rect);
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join(";", parts);
    }

    static string Round(PixelRect r) =>
        (r.X >> 4) + "," + (r.Y >> 4) + "," + (r.Width >> 4) + "," + (r.Height >> 4);

    static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    /// <summary>The whole scan as one log line (none = "no shell flyout windows").</summary>
    public static string Line(string prefix, IReadOnlyList<ShellCandidateReport> reports)
    {
        if (reports.Count == 0) return prefix + ": no shell flyout windows";
        var sb = new StringBuilder(prefix).Append(": ");
        for (int i = 0; i < reports.Count; i++)
        {
            if (i > 0) sb.Append(" | ");
            sb.Append(Describe(reports[i]));
        }
        return sb.ToString();
    }
}

/// <summary>
/// When to write the scan to the log: always when the keyboard is shown (forced), and when the
/// detected set changed, at most once per MinIntervalSeconds (the latest state is logged once the
/// interval is over, so the final state always reaches the log). UI thread.
/// </summary>
public sealed class ShellFlyoutLogGate
{
    public const double MinIntervalSeconds = 1.0;
    string? _logged;
    double _loggedAt = double.NegativeInfinity;

    public bool ShouldLog(string signature, double now, bool forced)
    {
        if (!forced)
        {
            if (signature == _logged) return false;
            if (now - _loggedAt < MinIntervalSeconds) return false;
        }
        _logged = signature;
        _loggedAt = now;
        return true;
    }

    public void Reset()
    {
        _logged = null;
        _loggedAt = double.NegativeInfinity;
    }
}

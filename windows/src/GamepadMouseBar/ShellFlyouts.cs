using System.Diagnostics;
using System.Text;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Finds the Windows shell flyouts that are drawn above every normal topmost window (Start, Search,
/// notification center, quick settings, ...): top-level windows owned by a
/// <see cref="ShellFlyoutPolicy.HostProcesses"/> process that are visible, not DWM-cloaked, not
/// minimized and of real size (<see cref="ShellFlyoutPolicy.IsShownFlyout"/>). Matching by process
/// name + DWMWA_CLOAKED needs no localized title or class name and no undocumented API; closed Start /
/// Search windows stay alive "visible" but cloaked, which is exactly what the cloak check filters.
/// Bounds: DWMWA_EXTENDED_FRAME_BOUNDS (physical pixels, the visible frame without the shadow); the
/// process is per-monitor DPI aware V2, so that matches Screen / SetWindowPos coordinates.
/// UI thread only (KeyboardForm's poll timer). Read-only: never activates, focuses or touches a flyout.
/// </summary>
internal sealed class ShellFlyoutProbe
{
    /// <summary>Host process ids are refreshed this often (the shell hosts restart rarely).</summary>
    const double PidRefreshSeconds = 3.0;

    readonly HashSet<uint> _pids = new();
    readonly Dictionary<uint, string> _names = new();
    double _pidsAt = double.NegativeInfinity;
    readonly StringBuilder _cls = new(256);
    bool _loggedFailure;

    public readonly record struct Flyout(PixelRect Bounds, string Process, string ClassName);

    /// <summary>Shown flyouts intersecting <paramref name="monitor"/>. Empty on any failure (never throws).</summary>
    public List<Flyout> Query(PixelRect monitor, double dpiScale, double now)
    {
        var found = new List<Flyout>();
        try
        {
            // Nothing found yet (shell still starting): look again sooner.
            if (now - _pidsAt >= (_pids.Count == 0 ? 1.0 : PidRefreshSeconds)) RefreshPids(now);
            if (_pids.Count == 0) return found;
            bool perMonitorAware = DisplayMetrics.ThreadDpiAwareness() == 2;
            Native.EnumWindowsProc proc = (hwnd, _) =>
            {
                Native.GetWindowThreadProcessId(hwnd, out uint pid);
                if (!_pids.Contains(pid)) return true;
                bool visible = Native.IsWindowVisible(hwnd);
                if (!visible) return true;
                bool cloakOk = Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0;
                if (!TryBounds(hwnd, perMonitorAware, out var bounds)) return true;
                if (!ShellFlyoutPolicy.IsShownFlyout(visible, Native.IsIconic(hwnd), cloakOk, cloaked, bounds, monitor, dpiScale))
                    return true;
                _cls.Clear();
                Native.GetClassName(hwnd, _cls, _cls.Capacity);
                found.Add(new Flyout(bounds, _names.TryGetValue(pid, out var n) ? n : "?", _cls.ToString()));
                return true;
            };
            Native.EnumWindows(proc, IntPtr.Zero);
            GC.KeepAlive(proc);
        }
        catch (Exception ex)
        {
            if (!_loggedFailure)
            {
                _loggedFailure = true;
                Logger.Write("keyboard: shell flyout probe failed (keyboard stays where it is): " + ex.Message);
            }
            found.Clear();
        }
        return found;
    }

    static bool TryBounds(IntPtr hwnd, bool perMonitorAware, out PixelRect bounds)
    {
        // DWMWA_EXTENDED_FRAME_BOUNDS is always physical pixels; only use it when our own coordinates
        // are physical too (per-monitor aware thread). Otherwise GetWindowRect is in our (virtualized)
        // coordinate space.
        if (perMonitorAware && Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Native.RECT r,
                System.Runtime.InteropServices.Marshal.SizeOf<Native.RECT>()) == 0 && r.Width > 0 && r.Height > 0)
        {
            bounds = PixelRect.FromLtrb(r.Left, r.Top, r.Right, r.Bottom);
            return true;
        }
        if (Native.GetWindowRect(hwnd, out var w) && w.Width > 0 && w.Height > 0)
        {
            bounds = PixelRect.FromLtrb(w.Left, w.Top, w.Right, w.Bottom);
            return true;
        }
        bounds = default;
        return false;
    }

    void RefreshPids(double now)
    {
        _pidsAt = now;
        _pids.Clear();
        _names.Clear();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                string name;
                try { name = p.ProcessName; }
                catch { continue; }
                if (!ShellFlyoutPolicy.IsHostProcess(name)) continue;
                _pids.Add((uint)p.Id);
                _names[(uint)p.Id] = name;
            }
        }
    }
}

using System.Diagnostics;
using System.Text;
using System.Windows.Automation;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Finds the Windows shell flyouts that are drawn above every normal topmost window (Start, Search,
/// notification center, quick settings, ...). Read-only: never activates, focuses or touches a flyout.
///
/// Every poll (KeyboardForm, 200 ms, UI thread) reads the top-level windows of the watched processes
/// (<see cref="ShellFlyoutPolicy.HostProcesses"/> plus the input hosts, which are only logged as
/// excluded) and the foreground window, and hands the facts to the pure
/// <see cref="ShellFlyoutResolver"/> (Core/ShellFlyoutDetection.cs): panel-sized windows are
/// obstacles as they are; a transparent FRAME (current Start / Search CoreWindows span the monitor or
/// the work area) is only trusted while its process owns the foreground window, and its visible panel
/// comes from UI Automation (<see cref="ShellPanelAutomation"/>, a background thread, cached) or,
/// until that answers or if it fails, from the Windows 11 Start panel estimate.
/// Bounds: DWMWA_EXTENDED_FRAME_BOUNDS (physical pixels); the process is per-monitor DPI aware V2.
/// </summary>
internal sealed class ShellFlyoutProbe : IDisposable
{
    /// <summary>Host process ids are refreshed this often (the shell hosts restart rarely).</summary>
    const double PidRefreshSeconds = 3.0;
    const double AlignmentRefreshSeconds = 5.0;

    readonly HashSet<uint> _pids = new();
    readonly Dictionary<uint, string> _names = new();
    double _pidsAt = double.NegativeInfinity;
    readonly StringBuilder _text = new(256);
    readonly ShellPanelAutomation _automation = new();
    bool _loggedFailure;
    bool _leftAligned;
    double _alignmentAt = double.NegativeInfinity;

    /// <summary>One poll: obstacles on <paramref name="monitor"/> plus a report per watched window (for the log). Never throws.</summary>
    public ShellFlyoutScan Query(PixelRect monitor, PixelRect workArea, double dpiScale, double now)
    {
        try
        {
            // Nothing found yet (shell still starting): look again sooner.
            if (now - _pidsAt >= (_pids.Count == 0 ? 1.0 : PidRefreshSeconds)) RefreshPids(now);
            if (now - _alignmentAt >= AlignmentRefreshSeconds) RefreshAlignment(now);
            var windows = ReadWindows();
            foreach (var frame in ShellFlyoutResolver.FramesNeedingPanel(windows, monitor, workArea, dpiScale))
                _automation.Request(frame.Hwnd, monitor, workArea, dpiScale, now);
            return ShellFlyoutResolver.Resolve(windows, monitor, workArea, dpiScale,
                hwnd => _automation.Cached(hwnd, now), _leftAligned);
        }
        catch (Exception ex)
        {
            if (!_loggedFailure)
            {
                _loggedFailure = true;
                Logger.Write("keyboard: shell flyout probe failed (keyboard stays where it is): " + ex.Message);
            }
            return new ShellFlyoutScan(Array.Empty<PixelRect>(), Array.Empty<ShellCandidateReport>());
        }
    }

    List<ShellWindowFacts> ReadWindows()
    {
        var list = new List<ShellWindowFacts>();
        var seen = new HashSet<IntPtr>();
        IntPtr fg = Native.GetForegroundWindow();
        uint fgPid = 0;
        if (fg != IntPtr.Zero) Native.GetWindowThreadProcessId(fg, out fgPid);
        bool perMonitorAware = DisplayMetrics.ThreadDpiAwareness() == 2;

        void Add(IntPtr hwnd, uint pid)
        {
            if (!seen.Add(hwnd)) return;
            bool visible = Native.IsWindowVisible(hwnd);
            // Hidden windows of the hosts are many and never matter: only the visible ones (and the
            // foreground window, whatever it is) are read further and reported.
            if (!visible && hwnd != fg) return;
            bool cloakOk = Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0;
            if (!cloakOk) cloaked = 0;
            TryBounds(hwnd, perMonitorAware, out var bounds);
            list.Add(new ShellWindowFacts(hwnd.ToInt64(), _names.TryGetValue(pid, out var n) ? n : "?",
                ReadClass(hwnd), ReadTitle(hwnd), visible, Native.IsIconic(hwnd), cloakOk, cloaked, bounds,
                pid != 0 && pid == fgPid));
        }

        if (_pids.Count > 0)
        {
            Native.EnumWindowsProc proc = (hwnd, _) =>
            {
                Native.GetWindowThreadProcessId(hwnd, out uint pid);
                if (_pids.Contains(pid)) Add(hwnd, pid);
                return true;
            };
            Native.EnumWindows(proc, IntPtr.Zero);
            GC.KeepAlive(proc);
        }
        // The foreground window of a host even if enumeration missed it (Start on recent builds is
        // reported "not registered with the window manager" until a secondary page opens).
        if (fg != IntPtr.Zero && _pids.Contains(fgPid))
        {
            IntPtr root = Native.GetAncestor(fg, GA_ROOT);
            Add(root != IntPtr.Zero ? root : fg, fgPid);
        }
        return list;
    }

    const uint GA_ROOT = 2;

    string ReadClass(IntPtr hwnd)
    {
        _text.Clear();
        Native.GetClassName(hwnd, _text, _text.Capacity);
        return _text.ToString();
    }

    string ReadTitle(IntPtr hwnd)
    {
        _text.Clear();
        Native.GetWindowText(hwnd, _text, _text.Capacity);
        return _text.ToString();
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
                if (!ShellFlyoutClassifier.IsWatched(name)) continue;
                _pids.Add((uint)p.Id);
                _names[(uint)p.Id] = name;
            }
        }
    }

    /// <summary>Taskbar alignment (TaskbarAl: 0 = left, missing / 1 = center, the Windows 11 default).</summary>
    void RefreshAlignment(double now)
    {
        _alignmentAt = now;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            _leftAligned = key?.GetValue("TaskbarAl") is int v && v == 0;
        }
        catch { _leftAligned = false; }
    }

    public void Dispose() => _automation.Dispose();
}

/// <summary>
/// UI Automation lookup of the visible panel inside a transparent Start / Search frame, on its own
/// background (MTA) thread: cross-process UIA calls can take tens of milliseconds, and seconds when
/// the provider is busy, so the UI thread never makes one. The UI thread posts the frame it wants
/// (latest request wins) and reads the cached answer; an answer older than RefreshSeconds is asked
/// for again while the frame stays shown. A lookup running longer than StuckSeconds is treated as
/// failed (the estimate is used) until it returns. Read-only: only bounding rectangles are read.
/// </summary>
internal sealed class ShellPanelAutomation : IDisposable
{
    const double RefreshSeconds = 0.5;
    const double StuckSeconds = 3.0;
    const double ForgetSeconds = 30.0;
    const int MaxElements = 160;
    const int MaxDepth = 5;

    sealed class Entry
    {
        public PixelRect? Panel;
        public double At = double.NegativeInfinity;
    }

    readonly object _gate = new();
    readonly Dictionary<long, Entry> _cache = new();
    (long Hwnd, PixelRect Monitor, PixelRect WorkArea, double Dpi)? _request;
    double _busySince = double.NaN;
    readonly AutoResetEvent _wake = new(false);
    Thread? _thread;
    volatile bool _disposed;
    bool _unavailable;
    readonly RateLimiter _log = RateLimiter.Synchronized(2.0);

    /// <summary>UI thread: make sure a fresh answer for <paramref name="hwnd"/> is on its way.</summary>
    public void Request(long hwnd, PixelRect monitor, PixelRect workArea, double dpi, double now)
    {
        lock (_gate)
        {
            if (_disposed || _unavailable) return;
            if (!double.IsNaN(_busySince)) return;   // one lookup at a time; the next poll asks again
            if (_cache.TryGetValue(hwnd, out var e) && now - e.At < RefreshSeconds) return;
            _request = (hwnd, monitor, workArea, dpi);
            if (_thread == null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "GMB-ShellPanelUIA" };
                _thread.SetApartmentState(ApartmentState.MTA);
                _thread.Start();
            }
        }
        _wake.Set();
    }

    /// <summary>UI thread: the cached panel of <paramref name="hwnd"/> (null = not known, failed, or the lookup is stuck).</summary>
    public PixelRect? Cached(long hwnd, double now)
    {
        lock (_gate)
        {
            if (!_cache.TryGetValue(hwnd, out var e)) return null;
            if (!double.IsNaN(_busySince) && now - _busySince > StuckSeconds) return null;
            return e.Panel;
        }
    }

    void Run()
    {
        while (!_disposed)
        {
            _wake.WaitOne();
            if (_disposed) return;
            (long Hwnd, PixelRect Monitor, PixelRect WorkArea, double Dpi) req;
            double started = Native.NowSeconds();
            lock (_gate)
            {
                if (_request is not { } r) continue;
                req = r;
                _request = null;
                _busySince = started;
            }
            PixelRect? panel = null;
            int elements = 0;
            string? error = null;
            try
            {
                (panel, elements) = Lookup(req.Hwnd, req.Monitor, req.WorkArea, req.Dpi);
            }
            catch (Exception ex) when (ex is FileNotFoundException or TypeLoadException or MissingMethodException)
            {
                error = "UI Automation unavailable: " + ex.Message;
                lock (_gate) _unavailable = true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;   // window gone / provider busy: the estimate is used
            }
            double done = Native.NowSeconds();
            lock (_gate)
            {
                _busySince = double.NaN;
                if (!_cache.TryGetValue(req.Hwnd, out var e)) _cache[req.Hwnd] = e = new Entry();
                // A failed lookup keeps the last good panel of this window (it rarely moves).
                if (error == null) e.Panel = panel;
                e.At = done;
                if (_cache.Count > 16)
                    foreach (var k in _cache.Where(kv => done - kv.Value.At > ForgetSeconds).Select(kv => kv.Key).ToList())
                        _cache.Remove(k);
            }
            if (_log.TryAcquire(done, out int suppressed))
            {
                string ms = ((done - started) * 1000).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
                Logger.Write("keyboard: ui automation " + req.Hwnd.ToString("x", System.Globalization.CultureInfo.InvariantCulture) + ": "
                    + (error ?? (panel is PixelRect p ? "panel " + p : "no panel-sized element")) + " (" + elements + " elements, " + ms + " ms"
                    + (suppressed > 0 ? ", " + suppressed + " more lookups" : "") + ")");
            }
        }
    }

    static (PixelRect? Panel, int Elements) Lookup(long hwnd, PixelRect monitor, PixelRect workArea, double dpi)
    {
        var root = AutomationElement.FromHandle(new IntPtr(hwnd));
        var walker = TreeWalker.RawViewWalker;
        var rects = new List<PixelRect>();
        var queue = new Queue<(AutomationElement El, int Depth)>();
        queue.Enqueue((root, 0));
        int visited = 0;
        while (queue.Count > 0 && visited < MaxElements)
        {
            var (el, depth) = queue.Dequeue();
            visited++;
            if (depth > 0)
            {
                bool offscreen;
                System.Windows.Rect b;
                try
                {
                    offscreen = el.Current.IsOffscreen;
                    b = el.Current.BoundingRectangle;
                }
                catch (ElementNotAvailableException) { continue; }
                if (offscreen) continue;   // nor its children
                if (!b.IsEmpty && double.IsFinite(b.X) && double.IsFinite(b.Y) && b.Width > 0 && b.Height > 0)
                    rects.Add(new PixelRect((int)Math.Round(b.X), (int)Math.Round(b.Y), (int)Math.Round(b.Width), (int)Math.Round(b.Height)));
            }
            if (depth >= MaxDepth) continue;
            var child = walker.GetFirstChild(el);
            while (child != null && visited + queue.Count < MaxElements)
            {
                queue.Enqueue((child, depth + 1));
                child = walker.GetNextSibling(child);
            }
        }
        return (ShellPanelLocator.ChoosePanel(rects, monitor, workArea, dpi), visited);
    }

    public void Dispose()
    {
        _disposed = true;
        _wake.Set();
    }
}

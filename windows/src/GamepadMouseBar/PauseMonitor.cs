using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GamepadMouseBar.Core;
using Microsoft.Win32;

namespace GamepadMouseBar;

/// <summary>
/// Watches the foreground app from its own thread. The registry, process and shell queries
/// here can take milliseconds, which would show up as a hitch in cursor motion.
/// </summary>
internal sealed class PauseMonitor : IDisposable
{
    const int PollMs = 200;

    // Built-in browsers / players (never auto-paused as a game; d-pad gets fullscreen-video keys).
    // Chinese entries are matched through ProcessIdentity (exe description / window title too),
    // because the exe names of some Chinese players are uncertain.
    static readonly string[] BrowserPlayers =
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "chromium",
        "vlc", "mpv", "mpc-hc", "mpc-hc64", "mpc-be", "mpc-be64", "potplayermini64", "potplayermini",
        "potplayer64", "potplayer", "wmplayer", "video.ui", "plex", "plexmediaplayer",
        "酷播", "qqlive", "qyclient", "qyplayer", "bilibili", "哔哩哔哩", "youkudesktop", "iqiyi", "tencentvideo",
        "qqplayer", "腾讯视频", "爱奇艺", "优酷"
    };

    static readonly HashSet<string> DesktopClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
    };

    sealed record State(string? AutoReason, string ForegroundProcess, bool FullscreenVideo, string ForegroundClass = "");

    readonly ManualResetEvent _stop = new(false);
    volatile State _state = new(null, "", false);

    public string? AutoReason => _state.AutoReason;
    public string ForegroundProcess => _state.ForegroundProcess;
    public string ForegroundClass => _state.ForegroundClass;
    public bool FullscreenVideo => _state.FullscreenVideo;

    // Exe path / version info per pid: reading them can take milliseconds, so cache.
    static readonly Dictionary<uint, (string Name, string Exe, string Description, string Product)> IdentityCache = new();

    public void Start(AppConfig cfg)
    {
        _state = Check(cfg);
        new Thread(() =>
        {
            while (!_stop.WaitOne(PollMs))
            {
                try { _state = Check(cfg); }
                catch (Exception ex) { Logger.Write("pause check failed: " + ex.Message); }
            }
        }) { IsBackground = true, Name = "PauseMonitor" }.Start();
    }

    public void Dispose() => _stop.Set();

    static State Check(AppConfig cfg)
    {
        var fg = ForegroundInfo();
        fg.Process ??= "";
        fg.ClassName ??= "";
        if (SteamRunningAppId() != 0) return new State("Steam game", fg.Process, false, fg.ClassName);
        if (!string.IsNullOrEmpty(fg.Process) &&
            cfg.PauseProcesses.Exists(p => string.Equals(p, fg.Process, StringComparison.OrdinalIgnoreCase)))
            return new State(fg.Process, fg.Process, false, fg.ClassName);

        var identity = new ForegroundIdentity(fg.Process, fg.Exe ?? "", fg.Description ?? "", fg.Product ?? "", fg.Title ?? "");
        bool player = ProcessIdentity.MatchesAny(BrowserPlayers, identity) || ProcessIdentity.MatchesAny(cfg.IgnoreProcesses, identity);
        if (player || IsDesktopOrSelf(fg)) return new State(null, fg.Process, player && fg.CoversMonitor, fg.ClassName);

        bool notifyFs = Native.SHQueryUserNotificationState(out int quns) == 0
            && quns is Native.QUNS_BUSY or Native.QUNS_RUNNING_D3D_FULL_SCREEN or Native.QUNS_PRESENTATION_MODE;
        string? reason = notifyFs ? "fullscreen game" : fg.CoversMonitor ? "borderless fullscreen" : null;
        return new State(reason, fg.Process, false, fg.ClassName);
    }

    static int SteamRunningAppId()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("RunningAppID") is int id) return id;
            if (key?.GetValue("RunningAppID") is long l) return (int)l;
        }
        catch { /* Steam not installed */ }
        return 0;
    }

    static bool IsDesktopOrSelf(FgInfo fg)
    {
        if (string.Equals(fg.Process, "GamepadMouseBar", StringComparison.OrdinalIgnoreCase)) return true;
        if (DesktopClasses.Contains(fg.ClassName)) return true;
        if (string.Equals(fg.Process, "explorer", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(fg.Title) || DesktopClasses.Contains(fg.ClassName)))
            return true;
        return false;
    }

    static FgInfo ForegroundInfo()
    {
        var info = new FgInfo();
        IntPtr hwnd = Native.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return info;
        var cls = new StringBuilder(256);
        Native.GetClassName(hwnd, cls, cls.Capacity);
        info.ClassName = cls.ToString();
        var title = new StringBuilder(512);
        Native.GetWindowText(hwnd, title, title.Capacity);
        info.Title = title.ToString();
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        try
        {
            using var p = Process.GetProcessById((int)pid);
            info.Process = p.ProcessName;
            var id = Identity(pid, p);
            info.Exe = id.Exe;
            info.Description = id.Description;
            info.Product = id.Product;
        }
        catch { info.Process = ""; }

        if (Native.GetWindowRect(hwnd, out var wr))
        {
            IntPtr mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
            var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfo(mon, ref mi))
            {
                info.CoversMonitor = Fullscreen.IsWindowFullscreen(hwnd);
            }
        }
        return info;
    }

    static (string Name, string Exe, string Description, string Product) Identity(uint pid, Process p)
    {
        if (IdentityCache.TryGetValue(pid, out var cached) && cached.Name == p.ProcessName) return cached;
        string exe = "", description = "", product = "";
        try
        {
            exe = p.MainModule?.FileName ?? "";
            if (exe.Length > 0)
            {
                var v = FileVersionInfo.GetVersionInfo(exe);
                description = v.FileDescription ?? "";
                product = v.ProductName ?? "";
            }
        }
        catch { /* elevated or exiting process: name-only matching */ }
        if (IdentityCache.Count > 64) IdentityCache.Clear();
        var entry = (p.ProcessName, exe, description, product);
        IdentityCache[pid] = entry;
        return entry;
    }

    struct FgInfo
    {
        public string Process;
        public string ClassName;
        public string Title;
        public string? Exe;
        public string? Description;
        public string? Product;
        public bool CoversMonitor;
    }
}

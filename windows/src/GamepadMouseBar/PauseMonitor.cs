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

    static readonly HashSet<string> BrowserPlayers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "chromium",
        "vlc", "mpv", "mpc-hc", "mpc-hc64", "mpc-be", "mpc-be64", "potplayermini64", "potplayermini",
        "wmplayer", "video.ui", "plex", "plexmediaplayer",
        "酷播", "qqlive", "qyclient", "bilibili", "youkudesktop", "iqiyi", "tencentvideo"
    };

    static readonly HashSet<string> DesktopClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
    };

    sealed record State(string? AutoReason, string ForegroundProcess, bool FullscreenVideo);

    readonly ManualResetEvent _stop = new(false);
    volatile State _state = new(null, "", false);

    public string? AutoReason => _state.AutoReason;
    public string ForegroundProcess => _state.ForegroundProcess;
    public bool FullscreenVideo => _state.FullscreenVideo;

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
        if (SteamRunningAppId() != 0) return new State("Steam game", fg.Process, false);
        if (!string.IsNullOrEmpty(fg.Process) &&
            cfg.PauseProcesses.Exists(p => string.Equals(p, fg.Process, StringComparison.OrdinalIgnoreCase)))
            return new State(fg.Process, fg.Process, false);

        bool ignored = cfg.IgnoreProcesses.Exists(p => string.Equals(p, fg.Process, StringComparison.OrdinalIgnoreCase));
        bool player = IsBrowserOrPlayer(fg.Process) || ignored;
        if (player || IsDesktopOrSelf(fg)) return new State(null, fg.Process, player && fg.CoversMonitor);

        bool notifyFs = Native.SHQueryUserNotificationState(out int quns) == 0
            && quns is Native.QUNS_BUSY or Native.QUNS_RUNNING_D3D_FULL_SCREEN or Native.QUNS_PRESENTATION_MODE;
        string? reason = notifyFs ? "fullscreen game" : fg.CoversMonitor ? "borderless fullscreen" : null;
        return new State(reason, fg.Process, false);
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

    static bool IsBrowserOrPlayer(string process) =>
        !string.IsNullOrEmpty(process) && BrowserPlayers.Contains(process);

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

    struct FgInfo
    {
        public string Process;
        public string ClassName;
        public string Title;
        public bool CoversMonitor;
    }
}

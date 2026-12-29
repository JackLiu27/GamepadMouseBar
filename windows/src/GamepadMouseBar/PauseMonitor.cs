using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GamepadMouseBar.Core;
using Microsoft.Win32;

namespace GamepadMouseBar;

internal sealed class PauseMonitor
{
    static readonly HashSet<string> BrowserPlayers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "chromium",
        "vlc", "mpv", "mpc-hc", "mpc-hc64", "mpc-be", "mpc-be64", "potplayermini64", "potplayermini",
        "wmplayer", "video.ui", "plex", "plexmediaplayer"
    };

    static readonly HashSet<string> DesktopClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"
    };

    public string? AutoReason { get; private set; }
    public string ForegroundProcess { get; private set; } = "";
    public bool FullscreenVideo { get; private set; }

    double _lastCheck = -1;

    public void Update(AppConfig cfg, double now)
    {
        if (_lastCheck >= 0 && now - _lastCheck < 0.20) return;
        _lastCheck = now;
        AutoReason = null;
        FullscreenVideo = false;

        var fg = ForegroundInfo();
        ForegroundProcess = fg.Process;

        if (SteamRunningAppId() != 0)
        {
            AutoReason = "Steam game";
            return;
        }

        if (!string.IsNullOrEmpty(fg.Process) &&
            cfg.PauseProcesses.Exists(p => string.Equals(p, fg.Process, StringComparison.OrdinalIgnoreCase)))
        {
            AutoReason = fg.Process;
            return;
        }

        bool ignored = cfg.IgnoreProcesses.Exists(p => string.Equals(p, fg.Process, StringComparison.OrdinalIgnoreCase));
        bool excluded = ignored || IsDesktopOrSelf(fg) || IsBrowserOrPlayer(fg.Process);

        if (IsBrowserOrPlayer(fg.Process) && fg.CoversMonitor)
            FullscreenVideo = true;

        if (excluded) return;

        bool notifyFs = false;
        if (Native.SHQueryUserNotificationState(out int quns) == 0)
            notifyFs = quns is Native.QUNS_BUSY or Native.QUNS_RUNNING_D3D_FULL_SCREEN or Native.QUNS_PRESENTATION_MODE;

        if ((notifyFs || fg.CoversMonitor) && !IsDesktopOrSelf(fg))
            AutoReason = notifyFs ? "fullscreen game" : "borderless fullscreen";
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
                info.CoversMonitor =
                    Math.Abs(wr.Left - mi.rcMonitor.Left) <= 2 &&
                    Math.Abs(wr.Top - mi.rcMonitor.Top) <= 2 &&
                    Math.Abs(wr.Right - mi.rcMonitor.Right) <= 2 &&
                    Math.Abs(wr.Bottom - mi.rcMonitor.Bottom) <= 2;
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

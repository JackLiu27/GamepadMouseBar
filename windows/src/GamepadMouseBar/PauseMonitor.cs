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

    sealed record State(string? AutoReason, string ForegroundProcess, bool FullscreenVideo, string ForegroundClass = "", bool SecureDesktop = false);

    readonly ManualResetEvent _stop = new(false);
    volatile State _state = new(null, "", false);
    bool _secureDeskSeen; // PauseMonitor thread only

    public string? AutoReason => _state.AutoReason;
    public string ForegroundProcess => _state.ForegroundProcess;
    public string ForegroundClass => _state.ForegroundClass;
    public bool FullscreenVideo => _state.FullscreenVideo;
    /// <summary>The UAC secure desktop / lock screen (Winlogon) is the input desktop and the input service runs. Never auto-pauses.</summary>
    public bool SecureDesktop => _state.SecureDesktop;
    /// <summary>Both from the same poll.</summary>
    public (string? AutoReason, bool SecureDesktop) Snapshot { get { var s = _state; return (s.AutoReason, s.SecureDesktop); } }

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

    /// <summary>Windows we fullscreened with Options: never auto-paused as games (see AutoPausePolicy).</summary>
    public SelfFullscreenRegistry SelfFullscreen { get; } = new();

    State Check(AppConfig cfg)
    {
        // Winlogon (UAC prompt, lock screen): GetForegroundWindow() is NULL and process queries fail.
        // With the input service running that is not a game, so Mouse Mode keeps running there and
        // InputInjector routes through the service. Without the service nothing can click there, so
        // everything stays exactly as it was before the service existed (the SCM is only asked while
        // the secure desktop is up, and the answer is cached).
        // "Running" alone is not enough (P0-3): InputServiceMonitor's last Ping must not say the worker is
        // dead or incompatible (unknown = trust SCM, as before). A UAC prompt appearing asks for a fresh check.
        bool secureDesk = IsSecureDesktopActive();
        if (secureDesk && !_secureDeskSeen) InputServiceMonitor.Request("secure desktop");
        _secureDeskSeen = secureDesk;
        bool secure = secureDesk && InputServiceInstaller.IsRunningCached() && InputServiceMonitor.CanServeSecureDesktop;
        InputInjector.SetSecureDesktop(secure);
        if (secure)
        {
            var d0 = AutoPausePolicy.Decide(new AutoPauseInput(new ForegroundIdentity(""), "", false, FullscreenNotifyState.None, SecureDesktop: true));
            return new State(d0.Reason, "", d0.FullscreenVideo, "", SecureDesktop: true);
        }
        var fg = ForegroundInfo();
        fg.Process ??= "";
        fg.ClassName ??= "";
        var identity = new ForegroundIdentity(fg.Process, fg.Exe ?? "", fg.Description ?? "", fg.Product ?? "", fg.Title ?? "");
        bool self = fg.Hwnd != 0 && SelfFullscreen.Observe(fg.Hwnd, fg.CoversMonitor, Native.NowSeconds());
        var notify = FullscreenNotifyState.None;
        if (Native.SHQueryUserNotificationState(out int quns) == 0)
            notify = quns switch
            {
                Native.QUNS_BUSY => FullscreenNotifyState.Busy,
                Native.QUNS_RUNNING_D3D_FULL_SCREEN => FullscreenNotifyState.D3DFullScreen,
                Native.QUNS_PRESENTATION_MODE => FullscreenNotifyState.Presentation,
                _ => FullscreenNotifyState.None
            };
        var input = new AutoPauseInput(identity, fg.ClassName, fg.CoversMonitor, notify,
            SteamGameRunning: SteamRunningAppId() != 0, SelfFullscreened: self, OwnProcess: fg.OwnProcess);
        var d = AutoPausePolicy.Decide(input, cfg.PauseProcesses, cfg.IgnoreProcesses);
        return new State(d.Reason, fg.Process, d.FullscreenVideo, fg.ClassName);
    }

    /// <summary>
    /// OpenInputDesktop with the least access: on Default this succeeds for any process in the session;
    /// on Winlogon (UAC secure desktop, lock screen) only SYSTEM may open it, so it fails with
    /// ERROR_ACCESS_DENIED. Two cheap syscalls every 200 ms on this thread, nothing on the cursor thread.
    /// </summary>
    internal static bool IsSecureDesktopActive()
    {
        IntPtr desk = SvcNative.OpenInputDesktop(0, false, SvcNative.DESKTOP_READOBJECTS);
        if (desk != IntPtr.Zero)
        {
            SvcNative.CloseDesktop(desk);
            return false;
        }
        return Marshal.GetLastWin32Error() == SvcNative.ERROR_ACCESS_DENIED;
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

    static FgInfo ForegroundInfo()
    {
        var info = new FgInfo();
        IntPtr hwnd = Native.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return info;
        info.Hwnd = hwnd.ToInt64();
        var cls = new StringBuilder(256);
        Native.GetClassName(hwnd, cls, cls.Capacity);
        info.ClassName = cls.ToString();
        var title = new StringBuilder(512);
        Native.GetWindowText(hwnd, title, title.Capacity);
        info.Title = title.ToString();
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        info.OwnProcess = pid == (uint)Environment.ProcessId;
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
        public long Hwnd;
        public bool OwnProcess;
    }
}

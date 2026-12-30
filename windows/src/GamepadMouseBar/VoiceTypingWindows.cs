using System.Diagnostics;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Win32 side of <see cref="VoiceTypingStopper"/>. Key work runs on the engine's key worker; delays are
/// timers, so neither the 1000 Hz cursor thread nor the key worker ever sleeps for the dismiss check.
/// </summary>
internal sealed class WinVoiceTypingHost : IVoiceTypingHost
{
    readonly ActionWorker _keys;

    public WinVoiceTypingHost(ActionWorker keys) => _keys = keys;

    public void TapWinH()
    {
        InputInjector.ReleaseModifiers();
        InputInjector.Chord(Vk.LWin, 0x48);
    }

    public void TapEscape() => InputInjector.Tap(Vk.Escape);

    public long ForegroundWindow() => Native.GetForegroundWindow().ToInt64();

    public void OnKeyWorker(Action work) => _keys.Post("voice typing", work);

    public void After(int ms, Action next) => _ = Task.Delay(ms).ContinueWith(_ =>
    {
        try { next(); }
        catch (Exception ex) { Logger.Write("voice typing: delayed check failed: " + ex.Message); }
    }, TaskScheduler.Default);

    public void Log(string message) => Logger.Write(message);

    /// <summary>
    /// Is the Win + H Voice Typing panel on screen? Windows 11 draws it (like the touch keyboard and the
    /// emoji / clipboard panels) in a top-level window of TextInputHost.exe. That window exists all the
    /// time and stays "visible" while idle, but DWM-cloaked; it is uncloaked only while a panel is shown.
    /// Matching by process name and DWMWA_CLOAKED needs no localized title or class name. Anything that
    /// goes wrong (no access, DWM call fails, enumeration throws) reports Unknown, which never sends Esc.
    /// </summary>
    public VoicePanelState QueryPanel()
    {
        try
        {
            var pids = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName(VoiceTypingDismissPolicy.HostProcessName))
            {
                using (p) pids.Add((uint)p.Id);
            }
            if (pids.Count == 0) return VoicePanelState.Hidden;
            bool visible = false, failed = false;
            Native.EnumWindowsProc proc = (hwnd, _) =>
            {
                Native.GetWindowThreadProcessId(hwnd, out uint pid);
                if (!pids.Contains(pid) || !Native.IsWindowVisible(hwnd)) return true;
                if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) != 0
                    || !Native.GetWindowRect(hwnd, out var r))
                {
                    failed = true;
                    return true;
                }
                if (!VoiceTypingDismissPolicy.IsShownPanel(true, cloaked, r.Right - r.Left, r.Bottom - r.Top)) return true;
                visible = true;
                return false;
            };
            Native.EnumWindows(proc, IntPtr.Zero);
            GC.KeepAlive(proc);
            if (visible) return VoicePanelState.Visible;
            return failed ? VoicePanelState.Unknown : VoicePanelState.Hidden;
        }
        catch
        {
            return VoicePanelState.Unknown;
        }
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Fn + D-pad shortcuts: bring an already-running app to the front, else launch it. Runs on the
/// GMB-Actions worker (never the cursor thread): process enumeration and the post-launch wait are slow.
///
/// Paths (each logged, so JackPC logs show which one ran):
/// - activated: the app has a real top-level window (shown, or minimized to the taskbar). Restore
///   it if minimized and force it to the foreground.
/// - relaunched-from-tray: the app runs but has no such window (minimized to the system tray, or
///   Chrome with every window closed). Re-run it: single-instance apps (Chrome, Claude, 酷播) then
///   un-hide or open a window themselves; we then focus that window.
/// - launched: not running. Shell folders (shell:MyComputerFolder) always open through
///   explorer.exe and are never matched against running processes (explorer.exe is the desktop).
/// The pure decisions live in GamepadMouseBar.Core (WindowCandidates, LaunchTargets).
/// </summary>
internal static class AppLauncher
{
    const int LaunchFocusTimeoutMs = 2000;
    const int LaunchFocusPollMs = 100;

    public static bool LaunchOrActivate(string path, out string displayName)
    {
        displayName = FnShortcuts.DisplayName(path);
        if (string.IsNullOrWhiteSpace(path)) return false;

        string resolved = ResolveTarget(path);
        var target = LaunchTargets.Classify(resolved);

        if (target.Kind == LaunchTargetKind.ShellFolder)
            return Launch("explorer.exe", target.Raw, displayName, "launched (shell folder via explorer)");

        if (!target.CanActivateExisting)
            return Launch(path, null, displayName, "launched");

        var pids = MatchingProcessIds(target);
        if (pids.Count > 0)
        {
            IntPtr hwnd = FindBestWindow(pids);
            if (hwnd != IntPtr.Zero)
            {
                bool wasIconic = Native.IsIconic(hwnd);
                bool front = ForceForeground(hwnd);
                Logger.Write("fn shortcut: activated " + displayName
                    + (wasIconic ? " (restored from taskbar)" : " (existing window)")
                    + (front ? "" : ", foreground denied"));
                return true;
            }
            // Running, but only hidden / tray / helper windows: re-run it so the app shows itself.
            if (!Launch(path, null, displayName, "relaunched-from-tray (running, no visible window; pids=" + pids.Count + ")"))
                return false;
        }
        else if (!Launch(path, null, displayName, "launched"))
        {
            return false;
        }

        FocusWhenWindowAppears(target, displayName);
        return true;
    }

    static bool Launch(string fileName, string? arguments, string displayName, string how)
    {
        try
        {
            // Lets the started process take the foreground when we hold that right ourselves.
            Native.AllowSetForegroundWindow(Native.ASFW_ANY);
            var psi = new ProcessStartInfo { FileName = fileName, UseShellExecute = true };
            if (arguments != null) psi.Arguments = arguments;
            using var _ = Process.Start(psi);
            Logger.Write("fn shortcut: " + how + " " + displayName);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Write("fn shortcut: failed to launch " + fileName + (arguments != null ? " " + arguments : "") + " (" + ex.Message + ")");
            return false;
        }
    }

    /// <summary>
    /// After a (re)launch, wait briefly for the app's window and pull it to the front: a process
    /// started by a background process is often not allowed to take the foreground on its own.
    /// </summary>
    static void FocusWhenWindowAppears(LaunchTarget target, string displayName)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < LaunchFocusTimeoutMs)
        {
            Thread.Sleep(LaunchFocusPollMs);
            var pids = MatchingProcessIds(target);
            if (pids.Count == 0) continue;
            IntPtr hwnd = FindBestWindow(pids);
            if (hwnd == IntPtr.Zero) continue;
            if (Native.GetForegroundWindow() == hwnd && !Native.IsIconic(hwnd)) return;
            bool front = ForceForeground(hwnd);
            Logger.Write("fn shortcut: focused " + displayName + " after launch (" + sw.ElapsedMilliseconds + " ms"
                + (front ? ")" : ", foreground denied)"));
            return;
        }
        Logger.Write("fn shortcut: no window for " + displayName + " within " + LaunchFocusTimeoutMs + " ms of launch");
    }

    static HashSet<uint> MatchingProcessIds(LaunchTarget target)
    {
        var pids = new HashSet<uint>();
        switch (target.Kind)
        {
            case LaunchTargetKind.Executable:
                if (string.IsNullOrWhiteSpace(target.ProcessName)) break;
                foreach (var process in Process.GetProcessesByName(target.ProcessName))
                {
                    using (process)
                    {
                        try { pids.Add((uint)process.Id); } catch { /* exited */ }
                    }
                }
                break;
            case LaunchTargetKind.PackagedApp:
                // The exe usually carries the AppId's name (Claude_…!Claude -> Claude.exe), but not
                // always: check that name first, then every process, by package family name.
                if (!string.IsNullOrWhiteSpace(target.AppId))
                    AddPackageProcesses(Process.GetProcessesByName(target.AppId), target, pids);
                if (pids.Count == 0)
                    AddPackageProcesses(Process.GetProcesses(), target, pids);
                break;
        }
        return pids;
    }

    static void AddPackageProcesses(Process[] processes, LaunchTarget target, HashSet<uint> pids)
    {
        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    uint pid = (uint)process.Id;
                    if (pid == 0 || pid == 4) continue;
                    ReadPackageFacts(pid, out string? family, out string? image);
                    if (LaunchTargets.ProcessMatchesPackage(target, family, image)) pids.Add(pid);
                }
                catch
                {
                    // exited, or access denied for a system process
                }
            }
        }
    }

    static void ReadPackageFacts(uint pid, out string? family, out string? image)
    {
        family = null;
        image = null;
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return;
        try
        {
            uint len = 0;
            int rc = Native.GetPackageFamilyName(h, ref len, null);
            if (rc != Native.APPMODEL_ERROR_NO_PACKAGE && len > 0)
            {
                var sb = new StringBuilder((int)len);
                if (Native.GetPackageFamilyName(h, ref len, sb) == 0) family = sb.ToString();
            }
            if (family == null)
            {
                uint size = 1024;
                var path = new StringBuilder((int)size);
                if (Native.QueryFullProcessImageName(h, 0, path, ref size)) image = path.ToString();
            }
        }
        finally
        {
            Native.CloseHandle(h);
        }
    }

    static IntPtr FindBestWindow(HashSet<uint> pids)
    {
        var handles = new List<IntPtr>();
        var facts = new List<WindowFacts>();
        Native.EnumWindowsProc proc = (hwnd, _) =>
        {
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!pids.Contains(pid)) return true;
            handles.Add(hwnd);
            facts.Add(ReadWindowFacts(hwnd));
            return true;
        };
        Native.EnumWindows(proc, IntPtr.Zero);
        GC.KeepAlive(proc);
        int best = WindowCandidates.PickBest(facts);
        return best >= 0 ? handles[best] : IntPtr.Zero;
    }

    static WindowFacts ReadWindowFacts(IntPtr hwnd)
    {
        bool cloaked = Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out int cloak, sizeof(int)) == 0 && cloak != 0;
        int w = 0, h = 0;
        if (Native.GetWindowRect(hwnd, out var r)) { w = r.Width; h = r.Height; }
        int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
        return new WindowFacts(
            Visible: Native.IsWindowVisible(hwnd),
            Iconic: Native.IsIconic(hwnd),
            Cloaked: cloaked,
            Width: w,
            Height: h,
            HasOwner: Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero,
            ToolWindow: (ex & Native.WS_EX_TOOLWINDOW) != 0,
            HasTitle: Native.GetWindowTextLength(hwnd) > 0);
    }

    /// <summary>
    /// Restore (if minimized) and foreground <paramref name="hwnd"/> although GamepadMouseBar is
    /// normally not the foreground process. Returns whether it ended up in the foreground.
    /// </summary>
    static bool ForceForeground(IntPtr hwnd)
    {
        // AttachThreadInput fails for a thread without a message queue; this worker has none yet.
        Native.PeekMessage(out _, IntPtr.Zero, 0, 0, Native.PM_NOREMOVE);

        if (Native.IsIconic(hwnd)) Native.ShowWindow(hwnd, Native.SW_RESTORE);

        IntPtr foreground = Native.GetForegroundWindow();
        uint thisThread = Native.GetCurrentThreadId();
        uint fgThread = foreground != IntPtr.Zero ? Native.GetWindowThreadProcessId(foreground, out _) : 0;
        uint targetThread = Native.GetWindowThreadProcessId(hwnd, out _);
        bool wasTopmost = (Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) & Native.WS_EX_TOPMOST) != 0;

        bool attachedFg = false, attachedTarget = false;
        try
        {
            if (fgThread != 0 && fgThread != thisThread)
                attachedFg = Native.AttachThreadInput(thisThread, fgThread, true);
            if (targetThread != 0 && targetThread != thisThread && targetThread != fgThread)
                attachedTarget = Native.AttachThreadInput(thisThread, targetThread, true);

            Native.AllowSetForegroundWindow(Native.ASFW_ANY);
            Native.BringWindowToTop(hwnd);
            Native.SetForegroundWindow(hwnd);

            if (Native.GetForegroundWindow() != hwnd)
            {
                // Z-order nudge: briefly topmost, then back (unless the window was topmost itself).
                const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW;
                Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, flags);
                if (!wasTopmost) Native.SetWindowPos(hwnd, Native.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
                Native.SetForegroundWindow(hwnd);
            }
        }
        finally
        {
            if (attachedTarget) Native.AttachThreadInput(thisThread, targetThread, false);
            if (attachedFg) Native.AttachThreadInput(thisThread, fgThread, false);
        }
        return Native.GetForegroundWindow() == hwnd;
    }

    /// <summary>A .lnk's TargetPath (empty for shortcuts to shell items: the .lnk itself is kept then).</summary>
    static string ResolveTarget(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return path;
        object? shell = null, shortcut = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return path;
            shell = Activator.CreateInstance(type);
            if (shell == null) return path;
            shortcut = type.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path });
            if (shortcut == null) return path;
            object? target = shortcut.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, shortcut, null);
            string resolved = target as string ?? "";
            return string.IsNullOrWhiteSpace(resolved) ? path : resolved;
        }
        catch
        {
            return path;
        }
        finally
        {
            if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }
}

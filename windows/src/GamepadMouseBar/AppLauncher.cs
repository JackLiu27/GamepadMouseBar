using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GamepadMouseBar;

internal static class AppLauncher
{
    public static bool LaunchOrActivate(string path, out string displayName)
    {
        displayName = GamepadMouseBar.Core.FnShortcuts.DisplayName(path);
        if (string.IsNullOrWhiteSpace(path)) return false;

        string target = ResolveTarget(path);
        if (TryActivateExisting(target, displayName))
            return true;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
            Logger.Write("fn shortcut: launched " + displayName);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Write("fn shortcut: failed to launch " + path + " (" + ex.Message + ")");
            return false;
        }
    }

    static bool TryActivateExisting(string target, string displayName)
    {
        var pids = MatchingProcessIds(target);
        if (pids.Count == 0) return false;

        IntPtr hwnd = FindBestWindow(pids);
        if (hwnd == IntPtr.Zero)
        {
            // Process is alive but has no window (Chrome with all windows closed).
            // Fall through to launch so the app opens a fresh window, then we focus it.
            return false;
        }

        ForceForeground(hwnd);
        Logger.Write("fn shortcut: activated " + displayName);
        return true;
    }

    static HashSet<uint> MatchingProcessIds(string target)
    {
        var pids = new HashSet<uint>();
        string processName = Path.GetFileNameWithoutExtension(target);
        if (string.IsNullOrWhiteSpace(processName)) return pids;

        foreach (var process in Process.GetProcessesByName(processName))
        {
            try
            {
                if (!ProcessMatchesTarget(process, target)) continue;
                pids.Add((uint)process.Id);
            }
            catch
            {
                // access denied for some system processes
            }
            finally
            {
                process.Dispose();
            }
        }
        return pids;
    }

    static bool ProcessMatchesTarget(Process process, string target)
    {
        try
        {
            string? module = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(module)) return true;
            return string.Equals(Path.GetFullPath(module), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(module), Path.GetFileName(target), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    static IntPtr FindBestWindow(HashSet<uint> pids)
    {
        IntPtr visible = IntPtr.Zero;
        IntPtr minimized = IntPtr.Zero;
        IntPtr hidden = IntPtr.Zero;
        Native.EnumWindowsProc proc = (hwnd, _) =>
        {
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (!pids.Contains(pid)) return true;
            if (Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero) return true;
            if (!Native.IsWindow(hwnd)) return true;

            if (Native.IsIconic(hwnd))
            {
                if (minimized == IntPtr.Zero) minimized = hwnd;
                return true;
            }
            if (Native.IsWindowVisible(hwnd))
            {
                if (visible == IntPtr.Zero) visible = hwnd;
                return true;
            }
            if (hidden == IntPtr.Zero) hidden = hwnd;
            return true;
        };
        Native.EnumWindows(proc, IntPtr.Zero);
        GC.KeepAlive(proc);

        if (visible != IntPtr.Zero) return visible;
        if (minimized != IntPtr.Zero) return minimized;
        return hidden;
    }

    static void ForceForeground(IntPtr hwnd)
    {
        if (Native.IsIconic(hwnd)) Native.ShowWindow(hwnd, Native.SW_RESTORE);
        else Native.ShowWindow(hwnd, Native.SW_SHOW);

        Native.AllowSetForegroundWindow(Native.ASFW_ANY);

        IntPtr foreground = Native.GetForegroundWindow();
        uint thisThread = Native.GetCurrentThreadId();
        uint fgThread = foreground != IntPtr.Zero ? Native.GetWindowThreadProcessId(foreground, out _) : 0;
        uint targetThread = Native.GetWindowThreadProcessId(hwnd, out _);

        bool attachedFg = false, attachedTarget = false;
        if (fgThread != 0 && fgThread != thisThread)
            attachedFg = Native.AttachThreadInput(thisThread, fgThread, true);
        if (targetThread != 0 && targetThread != thisThread && targetThread != fgThread)
            attachedTarget = Native.AttachThreadInput(thisThread, targetThread, true);

        Native.BringWindowToTop(hwnd);
        Native.SetForegroundWindow(hwnd);
        Native.SetFocus(hwnd);

        if (attachedTarget) Native.AttachThreadInput(thisThread, targetThread, false);
        if (attachedFg) Native.AttachThreadInput(thisThread, fgThread, false);
    }

    static string ResolveTarget(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return path;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return path;
            object? shell = Activator.CreateInstance(type);
            if (shell == null) return path;
            object? shortcut = type.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path });
            if (shortcut == null) return path;
            object? target = shortcut.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, shortcut, null);
            Marshal.ReleaseComObject(shortcut);
            Marshal.ReleaseComObject(shell);
            string resolved = target as string ?? "";
            return string.IsNullOrWhiteSpace(resolved) ? path : resolved;
        }
        catch
        {
            return path;
        }
    }
}

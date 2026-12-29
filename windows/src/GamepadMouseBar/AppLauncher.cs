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
        string processName = Path.GetFileNameWithoutExtension(target);
        if (!string.IsNullOrWhiteSpace(processName))
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                try
                {
                    IntPtr hwnd = process.MainWindowHandle;
                    if (hwnd == IntPtr.Zero) continue;
                    Native.ShowWindow(hwnd, Native.SW_RESTORE);
                    Native.SetForegroundWindow(hwnd);
                    Logger.Write("fn shortcut: activated " + displayName);
                    return true;
                }
                catch
                {
                    // try the next matching process
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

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

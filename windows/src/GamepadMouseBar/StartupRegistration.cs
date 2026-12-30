using GamepadMouseBar.Core;
using Microsoft.Win32;

namespace GamepadMouseBar;

/// <summary>
/// Start with Windows: either the HKCU Run value (normal, the default) or a Task Scheduler logon
/// task with highest privileges (elevated, opt-in). Never both, so the app never starts twice.
/// </summary>
internal static class StartupRegistration
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "GamepadMouseBar";

    // schtasks /Query costs ~50 ms: cache it, refresh after every change.
    static bool? _taskInstalled;

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (key == null) return;
        if (enabled)
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            key.SetValue(ValueName, "\"" + exe + "\"");
        }
        else key.DeleteValue(ValueName, false);
    }

    public static bool IsElevatedTaskInstalled()
    {
        _taskInstalled ??= ElevationHelper.Schtasks(ElevatedStartupTask.QueryArgs(), elevate: false, timeoutMs: 5000) == ElevationHelper.RunResult.Ok;
        return _taskInstalled.Value;
    }

    public static StartupMode CurrentMode() => StartupPlan.FromInstalled(IsEnabled(), IsElevatedTaskInstalled());

    /// <summary>
    /// Switches to <paramref name="mode"/>. Creating / deleting the elevated task goes through a UAC
    /// prompt when we are not elevated; if that is cancelled or fails nothing else changes either.
    /// </summary>
    public static ElevationHelper.RunResult Apply(StartupMode mode)
    {
        var target = StartupPlan.For(mode);
        bool hasTask = IsElevatedTaskInstalled();
        if (target.ElevatedTask != hasTask)
        {
            var r = target.ElevatedTask ? CreateTask() : ElevationHelper.Schtasks(ElevatedStartupTask.DeleteArgs(), elevate: true);
            _taskInstalled = null;
            if (r != ElevationHelper.RunResult.Ok)
            {
                Logger.Write("startup: elevated task " + (target.ElevatedTask ? "create" : "delete") + " -> " + r);
                return r;
            }
        }
        if (IsEnabled() != target.RunKey) SetEnabled(target.RunKey);
        Logger.Write("startup mode -> " + mode);
        return ElevationHelper.RunResult.Ok;
    }

    static ElevationHelper.RunResult CreateTask()
    {
        string exe = Environment.ProcessPath ?? Application.ExecutablePath;
        string user = Environment.UserDomainName + "\\" + Environment.UserName;
        string xmlPath = Path.Combine(Path.GetTempPath(), "GamepadMouseBar-startup-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            File.WriteAllText(xmlPath, ElevatedStartupTask.Xml(exe, user), System.Text.Encoding.Unicode);
            return ElevationHelper.Schtasks(ElevatedStartupTask.CreateArgs(xmlPath), elevate: true);
        }
        finally
        {
            try { File.Delete(xmlPath); } catch { /* temp file */ }
        }
    }
}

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

    // The COM query costs a few ms: cache it, refresh after every change.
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
        // Through COM, never schtasks /Query (blocked by security software: an installed task looked missing).
        _taskInstalled ??= TaskSchedulerCom.Exists();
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
            var r = ElevationHelper.StartupTask(target.ElevatedTask ? StartupTaskOp.Create : StartupTaskOp.Delete, InteractiveUser());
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

    /// <summary>DOMAIN\user of the user running the console: the logon trigger and principal of the task.</summary>
    static string InteractiveUser() => Environment.UserDomainName + "\\" + Environment.UserName;
}

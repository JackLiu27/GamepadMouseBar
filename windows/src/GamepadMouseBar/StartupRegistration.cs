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

    /// <summary>The COM query costs a few ms and the console asks on every render: cached (locked)
    /// for <see cref="TaskCacheSeconds"/>, invalidated after every change we make.</summary>
    const double TaskCacheSeconds = 30;
    static readonly TtlCache<TaskInstallState> TaskState = new(TaskCacheSeconds, Native.NowSeconds);

    static string CurrentExe => Environment.ProcessPath ?? Application.ExecutablePath;

    /// <summary>The raw Run value, or null when absent / unreadable.</summary>
    public static string? RunValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) as string;
        }
        catch { return null; }
    }

    /// <summary>A Run value exists (it starts *something* at logon, even if its path is stale).</summary>
    public static bool IsEnabled() => RunValuePath.IsPresent(RunValue());

    /// <summary>The Run value exists and starts this very exe.</summary>
    public static bool IsCurrent() => RunValuePath.PointsTo(RunValue(), CurrentExe);

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (key == null) return;
        if (enabled) key.SetValue(ValueName, RunValuePath.Format(CurrentExe));
        else key.DeleteValue(ValueName, false);
    }

    /// <summary>Installed / not installed; a failed query reads as not installed (UI display only).</summary>
    public static bool IsElevatedTaskInstalled() => QueryTaskState() == TaskInstallState.Installed;

    /// <summary>Through COM, never schtasks /Query (blocked by security software: an installed task looked missing).</summary>
    public static TaskInstallState QueryTaskState() => TaskState.Get(() => TaskSchedulerCom.Query() switch
    {
        true => TaskInstallState.Installed,
        false => TaskInstallState.NotInstalled,
        null => TaskInstallState.Unknown,
    });

    public static void InvalidateTaskCache() => TaskState.Invalidate();

    public static StartupMode CurrentMode() => StartupPlan.FromInstalled(IsEnabled(), IsElevatedTaskInstalled());

    /// <summary>
    /// Launch / resume: makes the Run value agree with the installed elevated task and config.json
    /// (<see cref="StartupReconciler"/>). The task always wins: if it exists any Run value is removed,
    /// so the app can never start twice at logon. Registry changes are applied here; config changes
    /// are returned for the caller to persist (only when <see cref="StartupReconcilePlan.ConfigChanged"/>).
    /// Never throws; failures are logged and leave things as they were.
    /// </summary>
    public static StartupReconcilePlan? Reconcile(bool configStartWithWindows, bool configElevatedStartup, string when)
    {
        try
        {
            InvalidateTaskCache();
            var observed = new StartupObserved(QueryTaskState(), RunValue(), CurrentExe, configStartWithWindows, configElevatedStartup);
            var plan = StartupReconciler.Plan(observed);
            if (plan.RemoveRunValue) SetEnabled(false);
            else if (plan.WriteRunValue) SetEnabled(true);
            if (!plan.NothingToDo || observed.Task == TaskInstallState.Unknown)
                Logger.Write("startup reconcile (" + when + "): task=" + observed.Task + " run=" + (RunValuePath.IsPresent(observed.RunValue) ? (RunValuePath.PointsTo(observed.RunValue, CurrentExe) ? "current" : "stale") : "none")
                    + " config=" + (configElevatedStartup ? "elevated" : configStartWithWindows ? "normal" : "off") + " -> " + plan.Reason);
            return plan;
        }
        catch (Exception ex)
        {
            Logger.Write("startup reconcile (" + when + ") failed: " + ex.Message);
            return null;
        }
    }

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
            InvalidateTaskCache();
            if (r != ElevationHelper.RunResult.Ok)
            {
                Logger.Write("startup: elevated task " + (target.ElevatedTask ? "create" : "delete") + " -> " + r);
                return r;
            }
        }
        // A Run value with a stale path counts as wrong too: rewrite it to this exe.
        if (target.RunKey ? !IsCurrent() : IsEnabled()) SetEnabled(target.RunKey);
        Logger.Write("startup mode -> " + mode);
        return ElevationHelper.RunResult.Ok;
    }

    /// <summary>DOMAIN\user of the user running the console: the logon trigger and principal of the task.</summary>
    static string InteractiveUser() => Environment.UserDomainName + "\\" + Environment.UserName;
}

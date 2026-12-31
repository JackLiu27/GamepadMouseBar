using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>Process elevation, elevated relaunch, and (possibly elevated) startup task changes.</summary>
internal static class ElevationHelper
{
    static readonly Lazy<bool> Elevated = new(() =>
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            // Under UAC the filtered token has Administrators as deny-only, so this is true only when elevated.
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    });

    public static bool IsElevated => Elevated.Value;

    public enum RunResult { Ok, Cancelled, Failed }

    /// <summary>
    /// Starts a new elevated instance. It asks this one to yield (SingleInstance) once it is up; this one
    /// keeps running until then, so a failed elevated start leaves it in place.
    /// Returns Cancelled if the user declined UAC; the caller then keeps running.
    /// </summary>
    public static RunResult RelaunchElevated()
    {
        string exe = Environment.ProcessPath ?? Application.ExecutablePath;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = WinArgs.Join(RelaunchArgs.Build(Environment.ProcessId)),
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
            };
            using var p = Process.Start(psi);
            Logger.Write("relaunch elevated: started");
            return p != null ? RunResult.Ok : RunResult.Failed;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == PrivilegeText.ErrorCancelled)
        {
            Logger.Write("relaunch elevated: UAC cancelled");
            return RunResult.Cancelled;
        }
        catch (Exception ex)
        {
            Logger.Write("relaunch elevated failed: " + ex.Message);
            return RunResult.Failed;
        }
    }

    /// <summary>
    /// Creates / deletes the elevated startup task through Task Scheduler COM. When not elevated this
    /// runs a second copy of us through a UAC prompt (<see cref="StartupTaskArgs"/>) that does only
    /// that and exits; declining the prompt is Cancelled and nothing changes.
    /// </summary>
    /// <param name="user">DOMAIN\user the task runs for: the interactive user, resolved before elevating.</param>
    public static RunResult StartupTask(StartupTaskOp op, string user, int timeoutMs = 120000)
    {
        string name = OpName(op);
        if (IsElevated) return RunStartupTaskHere(op, user) == 0 ? RunResult.Ok : RunResult.Failed;

        string exe = Environment.ProcessPath ?? Application.ExecutablePath;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = WinArgs.Join(StartupTaskArgs.Build(op, user)),
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
            };
            using var p = Process.Start(psi);
            if (p == null)
            {
                Logger.Write("startup task " + name + " (elevated helper) failed: process did not start");
                return RunResult.Failed;
            }
            if (!p.WaitForExit(timeoutMs))
            {
                Logger.Write("startup task " + name + " (elevated helper) failed: no exit after " + timeoutMs + " ms");
                return RunResult.Failed;
            }
            if (TaskSchedulerErrors.HelperSucceeded(p.ExitCode)) return RunResult.Ok;
            // The helper logged the HRESULT and message itself; this ties it to the caller.
            Logger.Write("startup task " + name + " (elevated helper) failed: exit=" + TaskSchedulerErrors.Hex(p.ExitCode));
            return RunResult.Failed;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == PrivilegeText.ErrorCancelled)
        {
            Logger.Write("startup task " + name + ": UAC cancelled");
            return RunResult.Cancelled;
        }
        catch (Exception ex)
        {
            Logger.Write("startup task " + TaskSchedulerErrors.Describe(name + " (elevated helper)", ex.HResult, ex.Message));
            return RunResult.Failed;
        }
    }

    /// <summary>
    /// Does the COM create / delete in this process (which must be elevated). Returns 0 or the failing
    /// HRESULT, which is also the elevated helper's exit code. Failures are logged.
    /// </summary>
    public static int RunStartupTaskHere(StartupTaskOp op, string? user)
    {
        string name = OpName(op);
        TaskSchedulerCom.Result r;
        try
        {
            if (op == StartupTaskOp.Create)
            {
                string exe = Environment.ProcessPath ?? Application.ExecutablePath;
                if (string.IsNullOrWhiteSpace(user)) user = Environment.UserDomainName + "\\" + Environment.UserName;
                r = TaskSchedulerCom.Register(ElevatedStartupTask.Xml(exe, user));
            }
            else r = TaskSchedulerCom.Delete();
        }
        catch (Exception ex) { r = new TaskSchedulerCom.Result(false, ex.HResult, ex.Message); }
        if (r.Ok)
        {
            Logger.Write("startup task " + name + ": ok" + (IsElevated ? "" : " (not elevated)"));
            return 0;
        }
        Logger.Write("startup task " + TaskSchedulerErrors.Describe(name, r.HResult, r.Message) + (IsElevated ? "" : " (not elevated)"));
        return TaskSchedulerErrors.HelperExitCode(r.HResult);
    }

    static string OpName(StartupTaskOp op) => op == StartupTaskOp.Create ? "create" : "delete";
}

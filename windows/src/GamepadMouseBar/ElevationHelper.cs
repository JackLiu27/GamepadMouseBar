using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>Process elevation, elevated relaunch, and (possibly elevated) schtasks runs.</summary>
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
    /// Starts a new elevated instance that waits for this one to exit (single-instance mutex).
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

    /// <summary>Runs schtasks.exe hidden; through a UAC prompt when <paramref name="elevate"/> and not already elevated.</summary>
    public static RunResult Schtasks(string[] args, bool elevate, int timeoutMs = 15000)
    {
        string schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        try
        {
            var psi = new ProcessStartInfo { FileName = schtasks, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            if (elevate && !IsElevated)
            {
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                psi.Arguments = WinArgs.Join(args);
            }
            else
            {
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                foreach (var a in args) psi.ArgumentList.Add(a);
            }
            using var p = Process.Start(psi);
            if (p == null) return RunResult.Failed;
            if (!psi.UseShellExecute) { p.StandardOutput.ReadToEndAsync(); p.StandardError.ReadToEndAsync(); }
            if (!p.WaitForExit(timeoutMs)) return RunResult.Failed;
            return p.ExitCode == 0 ? RunResult.Ok : RunResult.Failed;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == PrivilegeText.ErrorCancelled)
        {
            return RunResult.Cancelled;
        }
        catch (Exception ex)
        {
            Logger.Write("schtasks " + (args.Length > 0 ? args[0] : "") + " failed: " + ex.Message);
            return RunResult.Failed;
        }
    }
}

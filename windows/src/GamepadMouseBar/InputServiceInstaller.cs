using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using GamepadMouseBar.Core;
using Microsoft.Win32;

namespace GamepadMouseBar;

/// <summary>
/// Install / uninstall / status of GamepadMouseBarInputService through the SCM APIs.
/// Install copies the exe to %ProgramFiles%\GamepadMouseBar\InputService (administrators-only) and
/// registers that copy (quoted binPath + --input-service, LocalSystem, automatic, restart on failure).
/// Re-running it updates the copy and the configuration. Status needs no elevation.
/// An elevated app also updates an already installed, out-of-date copy in place by itself
/// (<see cref="AutoSyncHere"/>, driven by InputServiceMonitor); it never installs one.
/// </summary>
internal static class InputServiceInstaller
{
    static string ProgramFiles => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public static string InstallDir => InputServicePaths.InstallDir(ProgramFiles);
    public static string InstalledExe => InputServicePaths.InstalledExe(ProgramFiles);
    public static string LogDir => InputServicePaths.LogDir(ProgramFiles);

    const int StopTimeoutMs = 20000, StartTimeoutMs = 15000, HelperTimeoutMs = 180000;

    // ---- status (no elevation) ----

    static readonly object CacheGate = new();
    static (InputServiceStatus Status, long At) _cache = (default, long.MinValue);

    /// <summary>
    /// SCM state + health, cached for a second (the tray and console ask on every render). Cheap: the
    /// build comparison and the worker Ping come from InputServiceMonitor's last background check
    /// (no hashing and no pipe I/O on the UI thread).
    /// </summary>
    public static InputServiceStatus Status()
    {
        long now = Environment.TickCount64;
        lock (CacheGate)
            if (now - _cache.At < 1000) return _cache.Status;
        var state = QueryState();
        var m = InputServiceMonitor.Current;
        // The worker's liveness is only meaningful if the monitor saw the service running too.
        bool? alive = m.Scm == InputServiceState.Running && state == InputServiceState.Running ? m.WorkerAlive : null;
        var health = InputServiceHealthPolicy.Evaluate(state, InputServiceMonitor.Updating, InputInjector.ServiceIncompatible,
            state == InputServiceState.NotInstalled ? ServiceSyncState.Unknown : m.Sync, alive);
        var status = new InputServiceStatus(state, health, InputServiceHealthPolicy.NeedsUpdate(health));
        lock (CacheGate) _cache = (status, now);
        return status;
    }

    public static void InvalidateStatus()
    {
        lock (CacheGate)
        {
            _cache = (default, long.MinValue);
            _runningAt = long.MinValue;
        }
    }

    static bool _running;
    static long _runningAt = long.MinValue;

    /// <summary>PauseMonitor, only while the secure desktop is up: one SCM status query every 2 s at most.</summary>
    public static bool IsRunningCached()
    {
        long now = Environment.TickCount64;
        lock (CacheGate)
            if (now - _runningAt < 2000) return _running;
        bool running = QueryState() == InputServiceState.Running;
        lock (CacheGate) { _running = running; _runningAt = now; }
        return running;
    }

    public static InputServiceState QueryState()
    {
        IntPtr scm = SvcNative.OpenSCManagerW(null, null, SvcNative.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return InputServiceState.Unknown;
        try
        {
            IntPtr svc = SvcNative.OpenServiceW(scm, InputServiceNames.ServiceName, SvcNative.SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero)
                return Marshal.GetLastWin32Error() == SvcNative.ERROR_SERVICE_DOES_NOT_EXIST ? InputServiceState.NotInstalled : InputServiceState.Unknown;
            try
            {
                var st = new SvcNative.SERVICE_STATUS();
                if (!SvcNative.QueryServiceStatus(svc, ref st)) return InputServiceState.Unknown;
                return st.dwCurrentState switch
                {
                    SvcNative.SERVICE_RUNNING => InputServiceState.Running,
                    SvcNative.SERVICE_STOPPED => InputServiceState.Stopped,
                    SvcNative.SERVICE_START_PENDING => InputServiceState.Starting,
                    SvcNative.SERVICE_STOP_PENDING => InputServiceState.Stopping,
                    _ => InputServiceState.Unknown
                };
            }
            finally { SvcNative.CloseServiceHandle(svc); }
        }
        finally { SvcNative.CloseServiceHandle(scm); }
    }

    // ---- UI entry: elevates only for this action ----

    static int _busy;

    /// <summary>A manual install / uninstall or an auto-sync is running.</summary>
    public static bool Busy => Volatile.Read(ref _busy) == 1;

    /// <summary>Tray / console. Call off the UI thread: it may wait for a UAC prompt.</summary>
    public static ElevationHelper.RunResult Change(bool install)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return ElevationHelper.RunResult.Failed;
        try
        {
            if (ElevationHelper.IsElevated)
                return (install ? InstallHere() : UninstallHere()) == 0 ? ElevationHelper.RunResult.Ok : ElevationHelper.RunResult.Failed;
            int code = RunElevatedHelper(install ? InputServiceArgs.InstallFlag : InputServiceArgs.UninstallFlag, out bool cancelled);
            if (cancelled) return ElevationHelper.RunResult.Cancelled;
            return code == 0 ? ElevationHelper.RunResult.Ok : ElevationHelper.RunResult.Failed;
        }
        finally
        {
            InvalidateStatus();
            Volatile.Write(ref _busy, 0);
            InputServiceMonitor.Request("manual " + (install ? "install" : "uninstall"));
        }
    }

    // ---- command line: --install-input-service / --uninstall-input-service ----

    public static int RunCli(bool install)
    {
        // WinExe has no console: write to the one we were started from, if any, and always to the log.
        bool console = SvcNative.AttachConsole(SvcNative.ATTACH_PARENT_PROCESS);
        void Say(string line)
        {
            Logger.Write(line);
            if (console) try { Console.WriteLine(line); } catch { /* no console after all */ }
        }
        string what = install ? "install" : "uninstall";
        int code;
        if (ElevationHelper.IsElevated) code = install ? InstallHere() : UninstallHere();
        else
        {
            Say("input service " + what + ": requesting administrator rights (UAC)…");
            code = RunElevatedHelper(install ? InputServiceArgs.InstallFlag : InputServiceArgs.UninstallFlag, out bool cancelled);
            if (cancelled) code = SvcNative.ERROR_CANCELLED;
        }
        Say(code == 0
            ? "input service " + what + ": ok" + (install ? " (" + InputServiceNames.ServiceName + " running from " + InstalledExe + ")" : "")
            : "input service " + what + " failed: " + code + " (" + new Win32Exception(code).Message + "); see " + Logger.LogPath);
        return code;
    }

    static int RunElevatedHelper(string flag, out bool cancelled)
    {
        cancelled = false;
        string exe = Environment.ProcessPath ?? Application.ExecutablePath;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = flag,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
            };
            using var p = Process.Start(psi);
            if (p == null) { Logger.Write("input service " + flag + ": elevated helper did not start"); return 1; }
            if (!p.WaitForExit(HelperTimeoutMs)) { Logger.Write("input service " + flag + ": elevated helper did not exit"); return 1460; }
            if (p.ExitCode != 0) Logger.Write("input service " + flag + ": elevated helper exit=" + p.ExitCode);
            return p.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == PrivilegeText.ErrorCancelled)
        {
            Logger.Write("input service " + flag + ": UAC cancelled");
            cancelled = true;
            return SvcNative.ERROR_CANCELLED;
        }
        catch (Exception ex)
        {
            Logger.Write("input service " + flag + " failed: " + ex.Message);
            return 1;
        }
    }

    // ---- elevated work ----

    static int Fail(string step, int? error = null)
    {
        int err = error ?? Marshal.GetLastWin32Error();
        Logger.Write("input service: " + step + " failed err=" + err + " (" + new Win32Exception(err).Message + ")");
        return err == 0 ? 1 : err;
    }

    static int InstallHere()
    {
        string src = Environment.ProcessPath ?? "";
        if (src.Length == 0) { Logger.Write("input service install: unknown executable path"); return 1; }
        IntPtr scm = SvcNative.OpenSCManagerW(null, null, SvcNative.SC_MANAGER_CONNECT | SvcNative.SC_MANAGER_CREATE_SERVICE);
        if (scm == IntPtr.Zero) return Fail("OpenSCManager");
        IntPtr svc = IntPtr.Zero;
        try
        {
            const uint access = SvcNative.SERVICE_QUERY_STATUS | SvcNative.SERVICE_QUERY_CONFIG | SvcNative.SERVICE_CHANGE_CONFIG |
                                SvcNative.SERVICE_START | SvcNative.SERVICE_STOP | SvcNative.DELETE;
            svc = SvcNative.OpenServiceW(scm, InputServiceNames.ServiceName, access);
            if (svc != IntPtr.Zero) StopAndWait(svc);
            KillWorkers();

            int copy = CopyBinaries(src);
            if (copy != 0) return copy;

            string bin = InputServiceArgs.ServiceBinPath(InstalledExe);
            if (svc == IntPtr.Zero)
            {
                svc = SvcNative.CreateServiceW(scm, InputServiceNames.ServiceName, InputServiceNames.DisplayName, access,
                    SvcNative.SERVICE_WIN32_OWN_PROCESS, SvcNative.SERVICE_AUTO_START, SvcNative.SERVICE_ERROR_NORMAL,
                    bin, null, IntPtr.Zero, null, null /* LocalSystem */, null);
                if (svc == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == SvcNative.ERROR_SERVICE_MARKED_FOR_DELETE)
                        Logger.Write("input service: the old service is still marked for deletion (close services.msc, or reboot) and try again");
                    return Fail("CreateService", err);
                }
                Logger.Write("input service: created, binPath=" + bin);
            }
            else
            {
                if (!SvcNative.ChangeServiceConfigW(svc, SvcNative.SERVICE_WIN32_OWN_PROCESS, SvcNative.SERVICE_AUTO_START, SvcNative.SERVICE_ERROR_NORMAL,
                        bin, null, IntPtr.Zero, null, "LocalSystem", null, InputServiceNames.DisplayName))
                    return Fail("ChangeServiceConfig");
                Logger.Write("input service: updated, binPath=" + bin);
            }
            ConfigureExtras(svc);

            if (!SvcNative.StartServiceW(svc, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != SvcNative.ERROR_SERVICE_ALREADY_RUNNING)
                return Fail("StartService");
            if (!WaitForState(svc, SvcNative.SERVICE_RUNNING, StartTimeoutMs))
            {
                Logger.Write("input service: did not reach RUNNING within " + StartTimeoutMs / 1000 + " s; see " + LogDir);
                return 1053; // ERROR_SERVICE_REQUEST_TIMEOUT
            }
            Logger.Write("input service: installed and running");
            return 0;
        }
        catch (Exception ex)
        {
            Logger.Write("input service install failed: " + ex);
            return ex.HResult != 0 ? ex.HResult : 1;
        }
        finally
        {
            if (svc != IntPtr.Zero) SvcNative.CloseServiceHandle(svc);
            SvcNative.CloseServiceHandle(scm);
        }
    }

    static int UninstallHere()
    {
        IntPtr scm = SvcNative.OpenSCManagerW(null, null, SvcNative.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return Fail("OpenSCManager");
        try
        {
            IntPtr svc = SvcNative.OpenServiceW(scm, InputServiceNames.ServiceName,
                SvcNative.SERVICE_STOP | SvcNative.SERVICE_QUERY_STATUS | SvcNative.DELETE);
            if (svc == IntPtr.Zero)
            {
                if (Marshal.GetLastWin32Error() != SvcNative.ERROR_SERVICE_DOES_NOT_EXIST) return Fail("OpenService");
                Logger.Write("input service: not installed");
            }
            else
            {
                try
                {
                    StopAndWait(svc);
                    if (!SvcNative.DeleteService(svc) && Marshal.GetLastWin32Error() != SvcNative.ERROR_SERVICE_MARKED_FOR_DELETE)
                        return Fail("DeleteService");
                    Logger.Write("input service: deleted");
                }
                finally { SvcNative.CloseServiceHandle(svc); }
            }
            KillWorkers();
            RemoveInstallDir();
            return 0;
        }
        catch (Exception ex)
        {
            Logger.Write("input service uninstall failed: " + ex);
            return ex.HResult != 0 ? ex.HResult : 1;
        }
        finally { SvcNative.CloseServiceHandle(scm); }
    }

    static void StopAndWait(IntPtr svc)
    {
        var st = new SvcNative.SERVICE_STATUS();
        if (SvcNative.QueryServiceStatus(svc, ref st) && st.dwCurrentState == SvcNative.SERVICE_STOPPED) return;
        if (!SvcNative.ControlService(svc, SvcNative.SERVICE_CONTROL_STOP, ref st))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != SvcNative.ERROR_SERVICE_NOT_ACTIVE) Logger.Write("input service: stop request failed err=" + err);
        }
        if (!WaitForState(svc, SvcNative.SERVICE_STOPPED, StopTimeoutMs))
            Logger.Write("input service: did not stop within " + StopTimeoutMs / 1000 + " s");
    }

    static bool WaitForState(IntPtr svc, uint state, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        var st = new SvcNative.SERVICE_STATUS();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!SvcNative.QueryServiceStatus(svc, ref st)) return false;
            if (st.dwCurrentState == state) return true;
            if (state == SvcNative.SERVICE_RUNNING && st.dwCurrentState == SvcNative.SERVICE_STOPPED && sw.ElapsedMilliseconds > 1000) return false;
            Thread.Sleep(150);
        }
        return false;
    }

    /// <summary>Description, restart-on-failure (5 s / 10 s / 30 s, reset daily), and the single-file extraction folder.</summary>
    static void ConfigureExtras(IntPtr svc)
    {
        IntPtr text = Marshal.StringToHGlobalUni(InputServiceNames.Description);
        IntPtr desc = Marshal.AllocHGlobal(Marshal.SizeOf<SvcNative.SERVICE_DESCRIPTION>());
        IntPtr actions = Marshal.AllocHGlobal(Marshal.SizeOf<SvcNative.SC_ACTION>() * 3);
        IntPtr failure = Marshal.AllocHGlobal(Marshal.SizeOf<SvcNative.SERVICE_FAILURE_ACTIONS>());
        IntPtr flag = Marshal.AllocHGlobal(Marshal.SizeOf<SvcNative.SERVICE_FAILURE_ACTIONS_FLAG>());
        try
        {
            Marshal.StructureToPtr(new SvcNative.SERVICE_DESCRIPTION { lpDescription = text }, desc, false);
            if (!SvcNative.ChangeServiceConfig2W(svc, SvcNative.SERVICE_CONFIG_DESCRIPTION, desc)) Fail("set description");

            int size = Marshal.SizeOf<SvcNative.SC_ACTION>();
            int[] delays = { 5000, 10000, 30000 };
            for (int i = 0; i < delays.Length; i++)
                Marshal.StructureToPtr(new SvcNative.SC_ACTION { Type = SvcNative.SC_ACTION_RESTART, Delay = delays[i] }, actions + i * size, false);
            Marshal.StructureToPtr(new SvcNative.SERVICE_FAILURE_ACTIONS { dwResetPeriod = 86400, cActions = delays.Length, lpsaActions = actions }, failure, false);
            if (!SvcNative.ChangeServiceConfig2W(svc, SvcNative.SERVICE_CONFIG_FAILURE_ACTIONS, failure)) Fail("set failure actions");
            Marshal.StructureToPtr(new SvcNative.SERVICE_FAILURE_ACTIONS_FLAG { fFailureActionsOnNonCrashFailures = 1 }, flag, false);
            if (!SvcNative.ChangeServiceConfig2W(svc, SvcNative.SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, flag)) Fail("set failure flag");
        }
        finally
        {
            Marshal.FreeHGlobal(flag);
            Marshal.FreeHGlobal(failure);
            Marshal.FreeHGlobal(actions);
            Marshal.FreeHGlobal(desc);
            Marshal.FreeHGlobal(text);
        }
        try
        {
            // Self-contained single-file: native libraries are extracted at startup. For SYSTEM the
            // default lands under %SystemRoot%\Temp, where users can pre-create folders; use ours.
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + InputServiceNames.ServiceName, writable: true);
            key?.SetValue("Environment", new[] { "DOTNET_BUNDLE_EXTRACT_BASE_DIR=" + InputServicePaths.ExtractDir(ProgramFiles) }, RegistryValueKind.MultiString);
        }
        catch (Exception ex) { Logger.Write("input service: set environment failed: " + ex.Message); }
    }

    /// <summary>
    /// Copies the running build to the install folder (only administrators can write there, so the
    /// SYSTEM service never runs a user-writable exe). Single-file: the exe; dev build: the folder.
    /// </summary>
    static int CopyBinaries(string src)
    {
        string dir = InstallDir;
        if (!CreateSecureDir(dir)) return 5; // ERROR_ACCESS_DENIED: never run SYSTEM code from an unexpected ACL
        Directory.CreateDirectory(InputServicePaths.LogDir(ProgramFiles));
        Directory.CreateDirectory(InputServicePaths.ExtractDir(ProgramFiles));
        if (InputServicePaths.SamePath(src, InstalledExe)) return 0;
        var plan = PlanCopy(src);
        try
        {
            foreach (var (from, to) in plan.Copies)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                CopyWithRetry(from, to);
            }
            foreach (var stale in plan.Stale) TryDelete(stale);
            Logger.Write("input service: copied " + (plan.SingleFile ? src : AppContext.BaseDirectory) + " -> " + dir);
            return 0;
        }
        catch (Exception ex)
        {
            Logger.Write("input service: copy to " + dir + " failed: " + ex.Message);
            return ex.HResult != 0 ? ex.HResult : 1;
        }
    }

    sealed record CopyPlan(bool SingleFile, List<(string From, string To)> Copies, List<string> Stale);

    /// <summary>
    /// What an install writes. A framework / dev build has GamepadMouseBar.dll next to the exe; the
    /// published single file does not. Single-file also removes a dev build's leftover dlls from the
    /// install folder, so the installed build identity is exactly the exe (no "differs" forever).
    /// </summary>
    static CopyPlan PlanCopy(string src)
    {
        string dir = InstallDir;
        bool singleFile = BuildIdentity.IsSingleFileLayout(AppContext.BaseDirectory);
        var copies = new List<(string, string)>();
        var stale = new List<string>();
        if (singleFile)
        {
            copies.Add((src, InstalledExe));
            foreach (var dll in new[] { BuildIdentity.AppDll, BuildIdentity.CoreDll })
                if (File.Exists(Path.Combine(dir, dll))) stale.Add(Path.Combine(dir, dll));
        }
        else
        {
            string from = AppContext.BaseDirectory.TrimEnd('\\', '/');
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(from, file);
                if (rel.StartsWith("logs", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("extract", StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith(BackupDirName, StringComparison.OrdinalIgnoreCase)) continue;
                copies.Add((file, Path.Combine(dir, rel)));
            }
            // A dev build's apphost is named after the assembly too.
            if (!copies.Any(c => InputServicePaths.SamePath(c.Item2, InstalledExe))) copies.Add((src, InstalledExe));
        }
        return new CopyPlan(singleFile, copies, stale);
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { Logger.Write("input service: could not remove stale " + path + ": " + ex.Message); }
    }

    // ---- elevated silent auto-sync (InputServiceMonitor) ----

    const string BackupDirName = "previous";
    static string BackupDir => Path.Combine(InstallDir, BackupDirName);
    static string AutoSyncRecordPath => Path.Combine(InstallDir, "autosync.json");

    /// <summary>Last auto-sync attempt (admin-only folder, readable by users). Null when absent / unreadable.</summary>
    public static AutoSyncRecord? ReadAutoSyncRecord()
    {
        try { return File.Exists(AutoSyncRecordPath) ? ServiceAutoSyncPolicy.Parse(File.ReadAllText(AutoSyncRecordPath)) : null; }
        catch { return null; }
    }

    public static bool WriteAutoSyncRecord(AutoSyncRecord r)
    {
        try
        {
            string tmp = AutoSyncRecordPath + ".tmp";
            File.WriteAllText(tmp, ServiceAutoSyncPolicy.Serialize(r));
            File.Move(tmp, AutoSyncRecordPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Write("input service auto-sync: could not save the attempt record: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Elevated only, service already installed: stop → back up the files about to be replaced →
    /// copy this build over them → start (only if it was running). If the copy or the start fails,
    /// the backup is restored and the previous service started again. The service configuration
    /// (binPath, account, recovery) is not touched: same path, same service. Never installs.
    /// Returns 0 on success, otherwise a Win32-style error. Never throws.
    /// </summary>
    public static int AutoSyncHere(out string detail)
    {
        detail = "";
        if (!ElevationHelper.IsElevated) { detail = "not elevated"; return 5; }
        string src = Environment.ProcessPath ?? "";
        if (src.Length == 0) { detail = "unknown executable path"; return 1; }
        if (InputServicePaths.IsInside(src, InstallDir)) { detail = "running from the install folder"; return 1; }
        if (Interlocked.Exchange(ref _busy, 1) == 1) { detail = "busy"; return 170; } // ERROR_BUSY
        IntPtr scm = IntPtr.Zero, svc = IntPtr.Zero;
        try
        {
            scm = SvcNative.OpenSCManagerW(null, null, SvcNative.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) { detail = "OpenSCManager"; return Fail("auto-sync OpenSCManager"); }
            svc = SvcNative.OpenServiceW(scm, InputServiceNames.ServiceName,
                SvcNative.SERVICE_QUERY_STATUS | SvcNative.SERVICE_START | SvcNative.SERVICE_STOP);
            if (svc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                detail = err == SvcNative.ERROR_SERVICE_DOES_NOT_EXIST ? "not installed (never installed by auto-sync)" : "OpenService";
                return Fail("auto-sync OpenService", err);
            }
            var st = new SvcNative.SERVICE_STATUS();
            if (!SvcNative.QueryServiceStatus(svc, ref st)) { detail = "QueryServiceStatus"; return Fail("auto-sync QueryServiceStatus"); }
            bool wasRunning = st.dwCurrentState != SvcNative.SERVICE_STOPPED;

            Logger.Write("input service auto-sync: stopping the service (was " + (wasRunning ? "running" : "stopped") + ")");
            StopAndWait(svc);
            if (!SvcNative.QueryServiceStatus(svc, ref st) || st.dwCurrentState != SvcNative.SERVICE_STOPPED)
            {
                // Nothing was changed: leave it as it is.
                detail = "service did not stop";
                Logger.Write("input service auto-sync: the service did not stop; nothing replaced");
                return 1061; // ERROR_SERVICE_CANNOT_ACCEPT_CTRL
            }
            KillWorkers();

            var plan = PlanCopy(src);
            if (!Backup(plan, out var created))
            {
                detail = "backup failed";
                RestartAfterRollback(svc, wasRunning);
                return 1;
            }
            try
            {
                foreach (var (from, to) in plan.Copies)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    CopyWithRetry(from, to);
                }
                foreach (var stale in plan.Stale) TryDelete(stale);
            }
            catch (Exception ex)
            {
                detail = "copy failed: " + ex.Message;
                Logger.Write("input service auto-sync: copy failed (" + ex.Message + "); rolling back");
                Rollback(plan, created);
                RestartAfterRollback(svc, wasRunning);
                return ex.HResult != 0 ? ex.HResult : 1;
            }
            Logger.Write("input service auto-sync: replaced " + plan.Copies.Count + " file(s) in " + InstallDir + " (previous build kept in " + BackupDir + ")");

            if (!wasRunning)
            {
                detail = "updated (service left stopped, as it was)";
                return 0;
            }
            if (StartAndWait(svc))
            {
                detail = "updated and running";
                Logger.Write("input service auto-sync: updated and running");
                return 0;
            }
            detail = "new build did not start";
            Logger.Write("input service auto-sync: the new build did not start; rolling back to the previous build");
            StopAndWait(svc);
            KillWorkers();
            Rollback(plan, created);
            RestartAfterRollback(svc, wasRunning: true);
            return 1053; // ERROR_SERVICE_REQUEST_TIMEOUT
        }
        catch (Exception ex)
        {
            detail = "failed: " + ex.Message;
            Logger.Write("input service auto-sync failed: " + ex);
            return ex.HResult != 0 ? ex.HResult : 1;
        }
        finally
        {
            if (svc != IntPtr.Zero) SvcNative.CloseServiceHandle(svc);
            if (scm != IntPtr.Zero) SvcNative.CloseServiceHandle(scm);
            InvalidateStatus();
            Volatile.Write(ref _busy, 0);
        }
    }

    static bool StartAndWait(IntPtr svc)
    {
        if (!SvcNative.StartServiceW(svc, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != SvcNative.ERROR_SERVICE_ALREADY_RUNNING)
        {
            Fail("auto-sync StartService");
            return false;
        }
        return WaitForState(svc, SvcNative.SERVICE_RUNNING, StartTimeoutMs);
    }

    /// <summary>
    /// Copies every file the plan will overwrite or delete to InstallDir\previous (replacing an older
    /// backup). <paramref name="created"/> lists targets that don't exist yet (removed on rollback).
    /// </summary>
    static bool Backup(CopyPlan plan, out List<string> created)
    {
        created = new List<string>();
        try
        {
            if (Directory.Exists(BackupDir)) Directory.Delete(BackupDir, recursive: true);
            Directory.CreateDirectory(BackupDir);
            foreach (var target in plan.Copies.Select(c => c.To).Concat(plan.Stale))
            {
                if (!File.Exists(target)) { created.Add(target); continue; }
                string to = Path.Combine(BackupDir, Path.GetRelativePath(InstallDir, target));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(target, to, overwrite: true);
            }
            return true;
        }
        catch (Exception ex)
        {
            Logger.Write("input service auto-sync: backup to " + BackupDir + " failed: " + ex.Message + "; nothing replaced");
            return false;
        }
    }

    static void Rollback(CopyPlan plan, List<string> created)
    {
        int restored = 0, failed = 0;
        foreach (var target in plan.Copies.Select(c => c.To).Concat(plan.Stale))
        {
            try
            {
                string bak = Path.Combine(BackupDir, Path.GetRelativePath(InstallDir, target));
                if (File.Exists(bak)) { CopyWithRetry(bak, target); restored++; }
                else if (created.Contains(target, StringComparer.OrdinalIgnoreCase) && File.Exists(target)) File.Delete(target);
            }
            catch (Exception ex)
            {
                failed++;
                Logger.Write("input service auto-sync: rollback of " + target + " failed: " + ex.Message);
            }
        }
        Logger.Write("input service auto-sync: rolled back " + restored + " file(s)" + (failed > 0 ? ", " + failed + " failed" : ""));
    }

    static void RestartAfterRollback(IntPtr svc, bool wasRunning)
    {
        if (!wasRunning) return;
        Logger.Write(StartAndWait(svc)
            ? "input service auto-sync: previous build running again"
            : "input service auto-sync: the previous build did not start either; see " + LogDir);
    }

    static void CopyWithRetry(string from, string to)
    {
        for (int i = 0; ; i++)
        {
            try { File.Copy(from, to, overwrite: true); return; }
            catch (IOException) when (i < 20) { Thread.Sleep(250); }
            catch (UnauthorizedAccessException) when (i < 20) { Thread.Sleep(250); }
        }
    }

    /// <summary>SYSTEM / Administrators full control, Users read + execute, nothing inherited from a possibly loose parent.</summary>
    static bool CreateSecureDir(string dir)
    {
        try
        {
            var info = Directory.CreateDirectory(dir);
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            info.SetAccessControl(sec);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Write("input service: could not secure the install folder " + dir + ": " + ex.Message);
            return false;
        }
    }

    /// <summary>Workers still running from the install folder (service crashed / stop timed out).</summary>
    static void KillWorkers()
    {
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(InputServicePaths.ExeName)))
        {
            using (p)
            {
                if (p.Id == Environment.ProcessId) continue;
                string path = SvcNative.ProcessImagePath((uint)p.Id);
                if (path.Length == 0 || !InputServicePaths.IsInside(path, InstallDir)) continue;
                try
                {
                    p.Kill();
                    p.WaitForExit(3000);
                    Logger.Write("input service: terminated leftover pid " + p.Id);
                }
                catch (Exception ex) { Logger.Write("input service: could not terminate pid " + p.Id + ": " + ex.Message); }
            }
        }
    }

    static void RemoveInstallDir()
    {
        string me = Environment.ProcessPath ?? "";
        if (InputServicePaths.IsInside(me, InstallDir))
        {
            Logger.Write("input service: running from " + InstallDir + "; leaving the folder in place");
            return;
        }
        for (int i = 0; i < 10; i++)
        {
            try
            {
                if (Directory.Exists(InstallDir)) Directory.Delete(InstallDir, recursive: true);
                string parent = Path.GetDirectoryName(InstallDir)!;
                if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
                return;
            }
            catch (Exception ex) when (i < 9) { _ = ex; Thread.Sleep(300); }
            catch (Exception ex) { Logger.Write("input service: could not remove " + InstallDir + ": " + ex.Message); }
        }
    }
}

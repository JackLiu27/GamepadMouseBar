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
    static (InputServiceState State, bool NeedsUpdate, long At) _cache = (InputServiceState.Unknown, false, long.MinValue);

    /// <summary>SCM status, cached for a second (the tray and console ask on every render).</summary>
    public static (InputServiceState State, bool NeedsUpdate) Status()
    {
        long now = Environment.TickCount64;
        lock (CacheGate)
            if (now - _cache.At < 1000) return (_cache.State, _cache.NeedsUpdate);
        var state = QueryState();
        bool update = state != InputServiceState.NotInstalled && (InputInjector.ServiceIncompatible || VersionDiffers());
        lock (CacheGate) _cache = (state, update, now);
        return (state, update);
    }

    public static void InvalidateStatus()
    {
        lock (CacheGate)
        {
            _cache = (InputServiceState.Unknown, false, long.MinValue);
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

    static bool VersionDiffers()
    {
        try
        {
            string me = Environment.ProcessPath ?? "";
            if (me.Length == 0 || !File.Exists(InstalledExe) || InputServicePaths.SamePath(me, InstalledExe)) return false;
            return FileVersionInfo.GetVersionInfo(InstalledExe).FileVersion != FileVersionInfo.GetVersionInfo(me).FileVersion;
        }
        catch { return false; }
    }

    // ---- UI entry: elevates only for this action ----

    static int _busy;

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
        // A framework / dev build has GamepadMouseBar.dll next to the exe; the published single file does not.
        bool singleFile = !File.Exists(Path.Combine(AppContext.BaseDirectory, "GamepadMouseBar.dll"));
        try
        {
            if (singleFile) CopyWithRetry(src, InstalledExe);
            else
            {
                string from = AppContext.BaseDirectory.TrimEnd('\\', '/');
                foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(from, file);
                    if (rel.StartsWith("logs", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("extract", StringComparison.OrdinalIgnoreCase)) continue;
                    string to = Path.Combine(dir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    CopyWithRetry(file, to);
                }
                // A dev build's apphost is named after the assembly too.
                if (!File.Exists(InstalledExe)) CopyWithRetry(src, InstalledExe);
            }
            Logger.Write("input service: copied " + (singleFile ? src : AppContext.BaseDirectory) + " -> " + dir);
            return 0;
        }
        catch (Exception ex)
        {
            Logger.Write("input service: copy to " + dir + " failed: " + ex.Message);
            return ex.HResult != 0 ? ex.HResult : 1;
        }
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

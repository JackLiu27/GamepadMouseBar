using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// <c>GamepadMouseBar.exe --input-service</c>: the Windows service entry point (LocalSystem, session 0).
/// A lightweight supervisor like Sunshine's sunshinesvc: it keeps one
/// <c>--input-worker</c> running as SYSTEM in the active console session, restarts it when it dies
/// (with back-off) or when the console session / logged-on user changes, and kills it on stop. The
/// worker is in a kill-on-close job, so it never outlives the service.
/// </summary>
internal static class InputServiceHost
{
    // Delegates handed to native code: kept alive for the life of the process.
    static SvcNative.ServiceMainProc? _main;
    static SvcNative.HandlerExProc? _handler;
    static IntPtr _statusHandle;
    static readonly object StatusGate = new();
    static uint _checkPoint;
    static IntPtr _stopEvent, _wakeEvent;
    static readonly ConcurrentQueue<(SessionChange Change, uint Session)> Changes = new();
    static int _exitCode;

    public static int Run()
    {
        _main = ServiceMain;
        _handler = Handler;
        IntPtr name = Marshal.StringToHGlobalUni(InputServiceNames.ServiceName);
        try
        {
            var table = new[]
            {
                new SvcNative.SERVICE_TABLE_ENTRY { lpServiceName = name, lpServiceProc = Marshal.GetFunctionPointerForDelegate(_main) },
                new SvcNative.SERVICE_TABLE_ENTRY()
            };
            if (!SvcNative.StartServiceCtrlDispatcherW(table))
            {
                int err = Marshal.GetLastWin32Error();
                Logger.Write(err == SvcNative.ERROR_FAILED_SERVICE_CONTROLLER_CONNECT
                    ? "input service: " + InputServiceArgs.ServiceFlag + " is started by the Service Control Manager; install with " + InputServiceArgs.InstallFlag
                    : "input service: StartServiceCtrlDispatcher failed err=" + err);
                return err;
            }
            return _exitCode;
        }
        finally { Marshal.FreeHGlobal(name); }
    }

    static void ServiceMain(int argc, IntPtr argv)
    {
        _statusHandle = SvcNative.RegisterServiceCtrlHandlerExW(InputServiceNames.ServiceName, _handler!, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            Logger.Write("input service: RegisterServiceCtrlHandlerEx failed err=" + Marshal.GetLastWin32Error());
            _exitCode = 1;
            return;
        }
        _stopEvent = SvcNative.CreateEventW(IntPtr.Zero, true, false, null);
        _wakeEvent = SvcNative.CreateEventW(IntPtr.Zero, false, false, null);
        Report(SvcNative.SERVICE_START_PENDING, 0, 5000);
        Logger.Write("input service: starting pid=" + Environment.ProcessId + " exe=" + Environment.ProcessPath);
        var supervisor = new WorkerSupervisor();
        uint exit = 0;
        try
        {
            Report(SvcNative.SERVICE_RUNNING);
            supervisor.Run(_stopEvent, _wakeEvent, Changes);
        }
        catch (Exception ex)
        {
            Logger.Write("input service: supervisor failed: " + ex);
            exit = 1;
            _exitCode = 1;
        }
        finally
        {
            supervisor.Dispose();
            Logger.Write("input service: stopped");
            Report(SvcNative.SERVICE_STOPPED, exit);
        }
    }

    static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SvcNative.SERVICE_CONTROL_STOP:
            case SvcNative.SERVICE_CONTROL_SHUTDOWN:
                Report(SvcNative.SERVICE_STOP_PENDING, 0, 5000);
                SvcNative.SetEvent(_stopEvent);
                return SvcNative.ERROR_SUCCESS;
            case SvcNative.SERVICE_CONTROL_INTERROGATE:
                return SvcNative.ERROR_SUCCESS;
            case SvcNative.SERVICE_CONTROL_SESSIONCHANGE:
                uint session = WorkerSupervisorPolicy.NoSession;
                if (eventData != IntPtr.Zero) session = Marshal.PtrToStructure<SvcNative.WTSSESSION_NOTIFICATION>(eventData).dwSessionId;
                Changes.Enqueue(((SessionChange)eventType, session));
                SvcNative.SetEvent(_wakeEvent);
                return SvcNative.ERROR_SUCCESS;
            default:
                return SvcNative.ERROR_CALL_NOT_IMPLEMENTED;
        }
    }

    static void Report(uint state, uint exitCode = 0, uint waitHint = 0)
    {
        lock (StatusGate)
        {
            bool pending = state is SvcNative.SERVICE_START_PENDING or SvcNative.SERVICE_STOP_PENDING;
            var status = new SvcNative.SERVICE_STATUS
            {
                dwServiceType = SvcNative.SERVICE_WIN32_OWN_PROCESS,
                dwCurrentState = state,
                dwControlsAccepted = state == SvcNative.SERVICE_RUNNING
                    ? SvcNative.SERVICE_ACCEPT_STOP | SvcNative.SERVICE_ACCEPT_SHUTDOWN | SvcNative.SERVICE_ACCEPT_SESSIONCHANGE
                    : 0,
                dwWin32ExitCode = exitCode,
                dwCheckPoint = pending ? ++_checkPoint : 0,
                dwWaitHint = waitHint
            };
            if (!pending) _checkPoint = 0;
            if (!SvcNative.SetServiceStatus(_statusHandle, ref status))
                Logger.Write("input service: SetServiceStatus(" + state + ") failed err=" + Marshal.GetLastWin32Error());
        }
    }
}

/// <summary>Owns the worker process. Runs on the service's ServiceMain thread only.</summary>
internal sealed class WorkerSupervisor : IDisposable
{
    const string Desktop = @"winsta0\default";
    readonly IntPtr _job;
    readonly RetryBackoff _spawn = new(1, 30);
    IntPtr _process;
    uint _pid;
    uint _session = WorkerSupervisorPolicy.NoSession;
    double _startedAt;
    uint _lastActive = uint.MaxValue - 1;

    public WorkerSupervisor()
    {
        _job = SvcNative.CreateJobObjectW(IntPtr.Zero, null);
        if (_job == IntPtr.Zero)
        {
            Logger.Write("input service: CreateJobObject failed err=" + Marshal.GetLastWin32Error());
            return;
        }
        var info = new SvcNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = SvcNative.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | SvcNative.JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION;
        if (!SvcNative.SetInformationJobObject(_job, SvcNative.JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<SvcNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            Logger.Write("input service: SetInformationJobObject failed err=" + Marshal.GetLastWin32Error());
    }

    bool Alive => _process != IntPtr.Zero;

    public void Run(IntPtr stop, IntPtr wake, ConcurrentQueue<(SessionChange Change, uint Session)> changes)
    {
        while (true)
        {
            double now = Native.NowSeconds();
            while (changes.TryDequeue(out var c))
            {
                uint activeNow = SvcNative.WTSGetActiveConsoleSessionId();
                Logger.Write("input service: session change " + c.Change + " session=" + c.Session + " console=" + Session(activeNow));
                Apply(WorkerSupervisorPolicy.Reconcile(activeNow, Alive, _session, c.Change, c.Session), activeNow, c.Change.ToString(), now);
            }
            uint active = SvcNative.WTSGetActiveConsoleSessionId();
            if (active != _lastActive)
            {
                _lastActive = active;
                Logger.Write("input service: active console session " + Session(active));
            }
            Apply(WorkerSupervisorPolicy.Reconcile(active, Alive, _session), active, "check", now);

            double waitSeconds = WorkerSupervisorPolicy.PeriodicCheckSeconds;
            if (!Alive && !_spawn.CanAttempt(now)) waitSeconds = Math.Clamp(_spawn.NextAttemptAt - now, 0.05, waitSeconds);
            var handles = Alive ? new[] { stop, wake, _process } : new[] { stop, wake };
            uint r = SvcNative.WaitForMultipleObjects((uint)handles.Length, handles, false, (uint)(waitSeconds * 1000));
            if (r == SvcNative.WAIT_OBJECT_0) break;
            if (r == SvcNative.WAIT_OBJECT_0 + 2 && Alive) OnWorkerExited(Native.NowSeconds());
            else if (r == SvcNative.WAIT_FAILED)
            {
                Logger.Write("input service: wait failed err=" + Marshal.GetLastWin32Error());
                Thread.Sleep(500);
            }
        }
        StopWorker("service stopping");
    }

    static string Session(uint s) => s == WorkerSupervisorPolicy.NoSession ? "none" : s.ToString(System.Globalization.CultureInfo.InvariantCulture);

    void Apply(WorkerAction action, uint active, string why, double now)
    {
        switch (action)
        {
            case WorkerAction.Start:
                if (_spawn.CanAttempt(now)) Spawn(active, now);
                break;
            case WorkerAction.Stop:
                StopWorker(why);
                if (why == nameof(SessionChange.Logoff)) _spawn.Hold(now, WorkerSupervisorPolicy.LogoffHoldSeconds);
                break;
            case WorkerAction.Restart:
                StopWorker(why);
                Spawn(active, now);
                break;
        }
    }

    void OnWorkerExited(double now)
    {
        SvcNative.GetExitCodeProcess(_process, out uint code);
        double uptime = now - _startedAt;
        SvcNative.CloseHandle(_process);
        _process = IntPtr.Zero;
        if (uptime >= WorkerSupervisorPolicy.HealthyUptimeSeconds) _spawn.Reset();
        double delay = uptime >= WorkerSupervisorPolicy.HealthyUptimeSeconds ? 0 : _spawn.Fail(now);
        Logger.Write("input service: worker pid=" + _pid + " exited code=" + code + " after " + uptime.ToString("0.0") + " s"
            + (delay > 0 ? "; respawn in " + delay.ToString("0.#") + " s" : "; respawning"));
        _session = WorkerSupervisorPolicy.NoSession;
    }

    void Spawn(uint session, double now)
    {
        string exe = Environment.ProcessPath ?? "";
        IntPtr token = IntPtr.Zero, primary = IntPtr.Zero;
        try
        {
            if (!SvcNative.OpenProcessToken(SvcNative.GetCurrentProcess(),
                    SvcNative.TOKEN_DUPLICATE | SvcNative.TOKEN_QUERY | SvcNative.TOKEN_ASSIGN_PRIMARY | SvcNative.TOKEN_ADJUST_DEFAULT | SvcNative.TOKEN_ADJUST_SESSIONID,
                    out token))
            { SpawnFailed("OpenProcessToken", now); return; }
            if (!SvcNative.DuplicateTokenEx(token, SvcNative.MAXIMUM_ALLOWED, IntPtr.Zero, SvcNative.SecurityImpersonation, SvcNative.TokenPrimary, out primary))
            { SpawnFailed("DuplicateTokenEx", now); return; }
            // Same SYSTEM token, moved into the console session (needs SeTcbPrivilege, which SYSTEM has).
            uint s = session;
            if (!SvcNative.SetTokenInformation(primary, SvcNative.TokenSessionId, ref s, sizeof(uint)))
            { SpawnFailed("SetTokenInformation(TokenSessionId)", now); return; }

            var si = new SvcNative.STARTUPINFOW { cb = Marshal.SizeOf<SvcNative.STARTUPINFOW>(), lpDesktop = Desktop };
            var cmd = new StringBuilder(InputServiceArgs.WorkerCommandLine(exe, Environment.ProcessId));
            // Suspended until it is in the job; environment = the service's (DOTNET_BUNDLE_EXTRACT_BASE_DIR).
            if (!SvcNative.CreateProcessAsUserW(primary, exe, cmd, IntPtr.Zero, IntPtr.Zero, false,
                    SvcNative.CREATE_NO_WINDOW | SvcNative.CREATE_SUSPENDED | SvcNative.ABOVE_NORMAL_PRIORITY_CLASS,
                    IntPtr.Zero, Path.GetDirectoryName(exe), ref si, out var pi))
            { SpawnFailed("CreateProcessAsUser", now); return; }
            if (_job != IntPtr.Zero && !SvcNative.AssignProcessToJobObject(_job, pi.hProcess))
                Logger.Write("input service: AssignProcessToJobObject failed err=" + Marshal.GetLastWin32Error() + " (worker still stops with the service)");
            SvcNative.ResumeThread(pi.hThread);
            SvcNative.CloseHandle(pi.hThread);
            _process = pi.hProcess;
            _pid = pi.dwProcessId;
            _session = session;
            _startedAt = now;
            Logger.Write("input service: worker pid=" + _pid + " started in session " + session);
        }
        finally
        {
            if (primary != IntPtr.Zero) SvcNative.CloseHandle(primary);
            if (token != IntPtr.Zero) SvcNative.CloseHandle(token);
        }
    }

    void SpawnFailed(string step, double now)
    {
        int err = Marshal.GetLastWin32Error();
        double delay = _spawn.Fail(now);
        if (_spawn.Failures <= 5 || _spawn.Failures % 20 == 0)
            Logger.Write("input service: " + step + " failed err=" + err + "; retry in " + delay.ToString("0.#") + " s (failure " + _spawn.Failures + ")");
    }

    void StopWorker(string why)
    {
        if (!Alive) return;
        SvcNative.TerminateProcess(_process, 0);
        SvcNative.WaitForSingleObject(_process, 3000);
        SvcNative.CloseHandle(_process);
        _process = IntPtr.Zero;
        _session = WorkerSupervisorPolicy.NoSession;
        Logger.Write("input service: worker pid=" + _pid + " stopped (" + why + ")");
    }

    public void Dispose()
    {
        StopWorker("dispose");
        if (_job != IntPtr.Zero) SvcNative.CloseHandle(_job);
    }
}

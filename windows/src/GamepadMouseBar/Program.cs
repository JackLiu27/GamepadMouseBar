using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // Optional SYSTEM input service modes: parsed before anything else (no mutex, no UI, no tray).
        var service = InputServiceArgs.Parse(args);
        switch (service.Command)
        {
            case InputServiceCommand.Service:
                Logger.Init(InputServiceInstaller.LogDir, "InputService.log", Logger.ServiceMaxBytes);
                return InputServiceHost.Run();
            case InputServiceCommand.Worker:
                Logger.Init(InputServiceInstaller.LogDir, "InputWorker.log", Logger.ServiceMaxBytes);
                return InputWorker.Run(service.ServicePid);
        }
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GamepadMouseBar");
        if (service.Command is InputServiceCommand.Install or InputServiceCommand.Uninstall)
        {
            Logger.Init(dir);
            return InputServiceInstaller.RunCli(install: service.Command == InputServiceCommand.Install);
        }
        // Elevated helper (UAC from the console's Elevated Startup toggle): create / delete the
        // startup task through Task Scheduler COM, then exit with 0 or the HRESULT. No UI, no mutex.
        if (StartupTaskArgs.Parse(args) is StartupTaskRequest task)
        {
            Logger.Init(dir);
            return ElevationHelper.RunStartupTaskHere(task.Op, task.User);
        }
        Logger.Init(dir); // creates the folder; never throws
        // Before anything that can fail (mutex, config, startup reconciliation): early failures are logged.
        RegisterExceptionHandlers();
        try { return RunApp(args, dir); }
        catch (Exception ex)
        {
            Logger.Write("fatal: " + ex);
            return 1;
        }
    }

    static void RegisterExceptionHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Logger.Write("unhandled exception" + (e.IsTerminating ? " (terminating)" : "") + ": " + e.ExceptionObject);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Logger.Write("task exception: " + e.Exception);
            e.SetObserved();
        };
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            Logger.Write("ui exception: " + e.Exception);
        };
    }

    static int RunApp(string[] args, string dir)
    {
        bool elevated = ElevationHelper.IsElevated;
        // "以管理员重启": the old (standard) instance started us and keeps running until we ask it to
        // yield, so a failed elevated start never leaves the couch without a running instance.
        int? predecessor = RelaunchArgs.ParseWaitPid(args);

        var lockResult = SingleInstance.Acquire(elevated, out var instance);
        using (instance)
        {
            var peer = lockResult is InstanceLockResult.Acquired or InstanceLockResult.Abandoned ? PeerElevation.None
                : SingleInstance.ProbePeer(lockHeld: lockResult is InstanceLockResult.AlreadyExists or InstanceLockResult.AccessDenied);
            var action = SingleInstancePolicy.Decide(lockResult, elevated, peer, predecessor != null);
            Logger.Write("single instance: lock=" + lockResult + " self=" + (elevated ? "elevated" : "standard") + " peer=" + peer
                + (predecessor is int pp ? " predecessor=" + pp : "") + " -> " + action);

            if (action == SingleInstanceAction.RequestYield)
                action = TakeOver(instance, predecessor != null);

            switch (action)
            {
                case SingleInstanceAction.Run:
                case SingleInstanceAction.RunUnguarded:
                    break;
                case SingleInstanceAction.ActivateAndExit:
                    // No dialog, ever: the running instance shows a non-blocking toast.
                    if (!SingleInstance.SignalActivate()) Logger.Write("single instance: running instance not notified");
                    Logger.Write("single instance: already running; exiting quietly");
                    return 0;
                default:
                    Logger.Write("single instance: leaving the running instance in place; exiting quietly");
                    return 0;
            }

            instance.Publish();
            return RunTray(dir, elevated, instance);
        }
    }

    /// <summary>
    /// Elevated newcomer vs. a standard running instance: announce the waiter, ask it to yield, wait
    /// (bounded) for the mutex. On timeout the waiter is withdrawn first, then a grace wait covers an
    /// instance that committed to yield just before: never two instances, never none, never a dialog.
    /// </summary>
    static SingleInstanceAction TakeOver(SingleInstance instance, bool relaunched)
    {
        var waiter = SingleInstance.CreateYieldWaiter();
        try
        {
            bool signalled = waiter != null && SingleInstance.SignalYield();
            if (!SingleInstancePolicy.ShouldWaitAfterSignal(signalled, relaunched))
            {
                Logger.Write("single instance: could not ask the running instance to yield");
                return SingleInstancePolicy.AfterYield(YieldWaitResult.SignalFailed);
            }
            var waited = instance.WaitForOwnership(relaunched ? SingleInstancePolicy.WaitPidMs : SingleInstancePolicy.YieldWaitMs);
            if (SingleInstancePolicy.ShouldGraceWait(waited))
            {
                waiter?.Dispose();
                waiter = null;
                Logger.Write("single instance: running instance did not yield in time; withdrawing, grace wait");
                waited = instance.WaitForOwnership(SingleInstancePolicy.YieldGraceMs);
            }
            var action = SingleInstancePolicy.AfterYield(waited);
            Logger.Write("single instance: yield " + (signalled ? "signalled" : "not signalled") + ", wait " + waited + " -> " + action);
            return action;
        }
        finally { waiter?.Dispose(); }
    }

    static int RunTray(string dir, bool elevated, SingleInstance instance)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        ApplicationConfiguration.Initialize();
        string configPath = Path.Combine(dir, "config.json");
        var config = AppConfig.Load(configPath, out var configWarning);
        if (configWarning != null) Logger.Write("config: " + configWarning);
        ReconcileStartup(config, configPath);
        Logger.Write("privilege: " + PrivilegeText.State(elevated, zh: false));

        Logger.Write("launch; config=" + configPath);
        var tray = new TrayApp(config, dir, configPath);
        instance.Listen(tray.OnAnotherLaunch, tray.YieldToElevated);
        tray.BeforeExit = instance.MarkExiting;
        Application.Run(tray);
        Logger.Write("exit");
        return 0;
    }

    /// <summary>
    /// The installed elevated task wins over config.json (P0-2): any Run value is removed and config
    /// is corrected to elevated startup, so the app can never start twice at logon. Without the task,
    /// config drives the Run value as before (stale paths are rewritten). Never throws.
    /// </summary>
    static void ReconcileStartup(AppConfig config, string configPath)
    {
        var plan = StartupRegistration.Reconcile(config.StartWithWindows, config.ElevatedStartup, "launch");
        if (plan is not { ConfigChanged: true } p) return;
        try
        {
            config.StartWithWindows = p.ConfigStartWithWindows;
            config.ElevatedStartup = p.ConfigElevatedStartup;
            AppConfig.WriteAtomic(configPath, config.ToJson());
            Logger.Write("startup reconcile: config saved (startWithWindows=" + p.ConfigStartWithWindows + ", elevated=" + p.ConfigElevatedStartup + ")");
        }
        catch (Exception ex) { Logger.Write("startup reconcile: config save failed: " + ex.Message); }
    }
}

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
        // "以管理员重启": the elevated instance waits for the old one to release the single-instance mutex.
        if (RelaunchArgs.ParseWaitPid(args) is int oldPid)
        {
            try { using var old = System.Diagnostics.Process.GetProcessById(oldPid); old.WaitForExit(10000); }
            catch { /* already gone */ }
        }
        using var mutex = new Mutex(true, @"Local\GamepadMouseBar.Windows", out bool created);
        if (!created)
        {
            MessageBox.Show("GamepadMouseBar is already running.", "GamepadMouseBar",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        Directory.CreateDirectory(dir);
        Logger.Init(dir);

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            Logger.Write("ui exception: " + e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Logger.Write("unhandled exception: " + e.ExceptionObject);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Logger.Write("task exception: " + e.Exception);
            e.SetObserved();
        };
        string configPath = Path.Combine(dir, "config.json");
        var config = AppConfig.Load(configPath, out var configWarning);
        if (configWarning != null) Logger.Write("config: " + configWarning);
        // Normal startup is the HKCU Run value. With elevated startup the logon task starts us instead,
        // so the Run value must stay off (never both: the app would start twice).
        bool wantRunKey = StartupPlan.For(config.ElevatedStartup ? StartupMode.Elevated
            : config.StartWithWindows ? StartupMode.Normal : StartupMode.Off).RunKey;
        if (wantRunKey != StartupRegistration.IsEnabled())
            StartupRegistration.SetEnabled(wantRunKey);
        Logger.Write("privilege: " + PrivilegeText.State(ElevationHelper.IsElevated, zh: false));

        Logger.Write("launch; config=" + configPath);
        Application.Run(new TrayApp(config, dir, configPath));
        Logger.Write("exit");
        return 0;
    }
}

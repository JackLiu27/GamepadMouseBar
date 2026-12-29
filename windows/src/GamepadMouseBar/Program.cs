using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, @"Local\GamepadMouseBar.Windows", out bool created);
        if (!created)
        {
            MessageBox.Show("GamepadMouseBar is already running.", "GamepadMouseBar",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GamepadMouseBar");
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
        if (config.StartWithWindows != StartupRegistration.IsEnabled())
            StartupRegistration.SetEnabled(config.StartWithWindows);

        Logger.Write("launch; config=" + configPath);
        Application.Run(new TrayApp(config, dir, configPath));
        Logger.Write("exit");
    }
}

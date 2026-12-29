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

        ApplicationConfiguration.Initialize();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GamepadMouseBar");
        Directory.CreateDirectory(dir);
        Logger.Init(dir);
        string configPath = Path.Combine(dir, "config.json");
        var config = AppConfig.LoadOrCreate(configPath);
        if (config.StartWithWindows != StartupRegistration.IsEnabled())
            StartupRegistration.SetEnabled(config.StartWithWindows);

        Logger.Write("launch; config=" + configPath);
        Application.Run(new TrayApp(config, dir, configPath));
        Logger.Write("exit");
    }
}

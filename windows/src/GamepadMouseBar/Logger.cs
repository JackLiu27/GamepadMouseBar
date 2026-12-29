namespace GamepadMouseBar;

internal static class Logger
{
    static readonly object Gate = new();
    public static string LogPath { get; private set; } = "";

    public static void Init(string dir)
    {
        Directory.CreateDirectory(dir);
        LogPath = Path.Combine(dir, "GamepadMouseBar.log");
    }

    public static void Write(string message)
    {
        try
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}";
            lock (Gate) File.AppendAllText(LogPath, line);
        }
        catch { /* logging must never crash the app */ }
    }
}

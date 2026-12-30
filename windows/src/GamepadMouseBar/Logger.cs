namespace GamepadMouseBar;

internal static class Logger
{
    static readonly object Gate = new();
    public static string LogPath { get; private set; } = "";

    /// <summary>Size cap of the service / worker logs (they run for months without a restart).</summary>
    public const long ServiceMaxBytes = 1024 * 1024;

    /// <param name="maxBytes">When &gt; 0, a log already larger than this is moved to *.old.log first.</param>
    public static void Init(string dir, string fileName = "GamepadMouseBar.log", long maxBytes = 0)
    {
        try
        {
            Directory.CreateDirectory(dir);
            LogPath = Path.Combine(dir, fileName);
            if (maxBytes > 0)
            {
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > maxBytes)
                    File.Move(LogPath, Path.ChangeExtension(LogPath, ".old.log"), overwrite: true);
            }
        }
        catch { /* logging must never crash the app */ }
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

using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal static class Logger
{
    static volatile RotatingLogFile? _file;
    public static string LogPath { get; private set; } = "";

    /// <summary>Size cap of the service / worker logs (they run for months without a restart).</summary>
    public const long ServiceMaxBytes = 1024 * 1024;

    /// <param name="maxBytes">
    /// When &gt; 0 (service / worker logs): a log already larger than this is moved to *.old.log first,
    /// and the same cap and backup apply while running. 0 (the app log): capped at
    /// <see cref="LogRotationPolicy.AppMaxBytes"/>, rotated to GamepadMouseBar.log.1 (one backup).
    /// </param>
    public static void Init(string dir, string fileName = "GamepadMouseBar.log", long maxBytes = 0)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, fileName);
            LogPath = path;
            if (maxBytes > 0)
            {
                string backup = Path.ChangeExtension(path, ".old.log");
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > maxBytes) File.Move(path, backup, overwrite: true);
                }
                catch { /* keep appending to the big file */ }
                _file = new RotatingLogFile(path, maxBytes, backup);
            }
            else _file = new RotatingLogFile(path, LogRotationPolicy.AppMaxBytes);
        }
        catch { /* logging must never crash the app */ }
    }

    public static void Write(string message)
    {
        try
        {
            var file = _file;
            if (file == null) return;
            file.Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { /* logging must never crash the app */ }
    }
}

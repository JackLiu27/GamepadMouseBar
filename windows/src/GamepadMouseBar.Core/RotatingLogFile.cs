using System.Text;

namespace GamepadMouseBar.Core;

/// <summary>When to rotate: pure, so the thresholds are tested without a file system.</summary>
public static class LogRotationPolicy
{
    /// <summary>Main app log cap (GamepadMouseBar.log → GamepadMouseBar.log.1, one backup).</summary>
    public const long AppMaxBytes = 5L * 1024 * 1024;

    /// <summary>After a failed rotation (file locked by another process, AV scan…), append this much
    /// more before trying again, so a stuck rename does not cost a stat on every line.</summary>
    public const long RetryAfterBytes = 64 * 1024;

    public static bool ShouldRotate(long currentBytes, long appendBytes, long maxBytes) =>
        maxBytes > 0 && currentBytes > 0 && currentBytes + appendBytes > maxBytes;

    /// <summary>"GamepadMouseBar.log" → "GamepadMouseBar.log.1".</summary>
    public static string BackupPath(string logPath) => logPath + ".1";
}

/// <summary>
/// Append-only log file with a size cap and one backup. Thread-safe (one lock per instance) and it
/// never throws: logging must not crash the app. If rotation fails the line is appended anyway and
/// rotation is retried later. Sizes are tracked in memory and re-read from disk before rotating, so
/// another process appending to the same file (a second instance that is about to exit) is fine.
/// </summary>
public sealed class RotatingLogFile
{
    readonly object _gate = new();
    long _size = -1;
    long _nextAttemptAt;

    public RotatingLogFile(string path, long maxBytes, string? backupPath = null)
    {
        Path = path;
        MaxBytes = maxBytes;
        BackupPath = backupPath ?? LogRotationPolicy.BackupPath(path);
    }

    public string Path { get; }
    public string BackupPath { get; }
    public long MaxBytes { get; }

    /// <summary>Number of successful rotations (tests / diagnostics).</summary>
    public int Rotations { get; private set; }

    /// <summary>Number of failed rotation attempts.</summary>
    public int RotationFailures { get; private set; }

    /// <summary>Appends <paramref name="text"/> as is (the caller adds the newline). Never throws.</summary>
    public void Append(string text)
    {
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            lock (_gate)
            {
                if (_size < 0) _size = CurrentLength();
                if (MaxBytes > 0 && _size >= _nextAttemptAt && LogRotationPolicy.ShouldRotate(_size, bytes.Length, MaxBytes))
                {
                    // Another process may have rotated already: trust the disk, not our counter.
                    _size = CurrentLength();
                    if (LogRotationPolicy.ShouldRotate(_size, bytes.Length, MaxBytes)) Rotate();
                }
                AppendBytes(bytes);
            }
        }
        catch { /* logging must never crash the app */ }
    }

    void Rotate()
    {
        try
        {
            File.Move(Path, BackupPath, overwrite: true);
            _size = 0;
            _nextAttemptAt = 0;
            Rotations++;
        }
        catch
        {
            RotationFailures++;
            _nextAttemptAt = _size + LogRotationPolicy.RetryAfterBytes;
        }
    }

    void AppendBytes(byte[] bytes)
    {
        try
        {
            using var fs = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.Write(bytes, 0, bytes.Length);
            _size += bytes.Length;
        }
        catch { _size = -1; /* re-stat next time */ }
    }

    long CurrentLength()
    {
        try
        {
            var info = new FileInfo(Path);
            return info.Exists ? info.Length : 0;
        }
        catch { return 0; }
    }
}

using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public sealed class LogRotationTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "gmb-log-" + Guid.NewGuid().ToString("N"));

    public LogRotationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    string LogPath => Path.Combine(_dir, "GamepadMouseBar.log");

    [Fact]
    public void Policy_Thresholds()
    {
        Assert.Equal(5L * 1024 * 1024, LogRotationPolicy.AppMaxBytes);
        Assert.False(LogRotationPolicy.ShouldRotate(0, 100, 50));          // empty file: never
        Assert.False(LogRotationPolicy.ShouldRotate(40, 10, 50));          // exactly at the cap
        Assert.True(LogRotationPolicy.ShouldRotate(41, 10, 50));
        Assert.False(LogRotationPolicy.ShouldRotate(1000, 10, 0));         // 0 = no cap
        Assert.Equal(@"C:\x\GamepadMouseBar.log.1", LogRotationPolicy.BackupPath(@"C:\x\GamepadMouseBar.log"));
    }

    [Fact]
    public void Rotates_ToDotOne_KeepsOneBackup()
    {
        var log = new RotatingLogFile(LogPath, maxBytes: 100);
        string line = new string('a', 39) + "\n"; // 40 bytes
        log.Append(line); // 40
        log.Append(line); // 80
        Assert.False(File.Exists(LogPath + ".1"));
        log.Append(line); // would be 120 -> rotate first
        Assert.True(File.Exists(LogPath + ".1"));
        Assert.Equal(80, new FileInfo(LogPath + ".1").Length);
        Assert.Equal(40, new FileInfo(LogPath).Length);
        // Second rotation overwrites the old backup: still exactly one.
        log.Append(line);
        log.Append(line);
        Assert.Equal(2, log.Rotations);
        Assert.Equal(80, new FileInfo(LogPath + ".1").Length);
        Assert.Equal(40, new FileInfo(LogPath).Length);
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public void ExistingBigFile_IsRotatedOnTheFirstWrite()
    {
        File.WriteAllText(LogPath, new string('x', 500));
        var log = new RotatingLogFile(LogPath, maxBytes: 100);
        log.Append("hello\n");
        Assert.Equal(500, new FileInfo(LogPath + ".1").Length);
        Assert.Equal("hello\n", File.ReadAllText(LogPath));
    }

    [Fact]
    public void FailedRotation_KeepsAppending_AndRetriesLater()
    {
        // The backup name is a directory: File.Move cannot overwrite it, so rotation fails.
        Directory.CreateDirectory(LogPath + ".1");
        var log = new RotatingLogFile(LogPath, maxBytes: 100);
        string line = new string('b', 49) + "\n"; // 50 bytes
        for (int i = 0; i < 5; i++) log.Append(line);
        Assert.Equal(250, new FileInfo(LogPath).Length); // nothing lost
        Assert.Equal(0, log.Rotations);
        int failures = log.RotationFailures;
        Assert.InRange(failures, 1, 2); // retried only after RetryAfterBytes more, not on every line
        // Once the obstacle is gone, rotation resumes.
        Directory.Delete(LogPath + ".1");
        long big = LogRotationPolicy.RetryAfterBytes + 100;
        log.Append(new string('c', (int)big) + "\n");
        log.Append(line);
        Assert.True(log.Rotations >= 1);
        Assert.True(File.Exists(LogPath + ".1"));
    }

    [Fact]
    public void NeverThrows_OnAnUnwritablePath()
    {
        var log = new RotatingLogFile(Path.Combine(_dir, "missing-dir", "sub", "x.log"), maxBytes: 10);
        log.Append("line\n");
        log.Append(new string('z', 100));
        var empty = new RotatingLogFile("", maxBytes: 10);
        empty.Append("line\n");
    }

    [Fact]
    public void ConcurrentWriters_LoseNoLines_AndStayUnderTheCapPlusOneLine()
    {
        var log = new RotatingLogFile(LogPath, maxBytes: 4096);
        string line = new string('q', 31) + "\n"; // 32 bytes
        Parallel.For(0, 1000, _ => log.Append(line));
        long total = new FileInfo(LogPath).Length + (File.Exists(LogPath + ".1") ? new FileInfo(LogPath + ".1").Length : 0);
        // Older backups are overwritten by design; what remains must be whole lines within the caps.
        Assert.True(new FileInfo(LogPath).Length <= 4096);
        Assert.True(total % 32 == 0);
        Assert.True(log.Rotations > 0);
        Assert.All(File.ReadAllLines(LogPath), l => Assert.Equal(31, l.Length));
    }

    [Fact]
    public void CustomBackupPath_ForServiceLogs()
    {
        string backup = Path.Combine(_dir, "InputService.old.log");
        var log = new RotatingLogFile(Path.Combine(_dir, "InputService.log"), 10, backup);
        log.Append("0123456789\n");
        log.Append("next\n");
        Assert.True(File.Exists(backup));
    }
}

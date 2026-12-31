using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace GamepadMouseBar.Core;

// Pure logic for keeping the optional SYSTEM input service in step with the app (audit P0-3):
// build identity (content hash), the Ping health probe, recoverable incompatibility, the health
// state shown in the tray / console, and the elevated silent auto-sync decision with its loop guard.
// FileVersion is hard-coded in the csproj, so it can't tell two builds apart: content hashes can.

/// <summary>
/// Build identity = SHA-256 over the SHA-256 of each file the installer copies that actually holds
/// code. Single-file publish: the exe is the whole app. Framework / dev build: the apphost exe plus
/// GamepadMouseBar.dll and GamepadMouseBar.Core.dll (the apphost alone is the same for every build).
/// The app, the installed copy and the running worker all use this same function.
/// </summary>
public static class BuildIdentity
{
    public const string AppDll = "GamepadMouseBar.dll";
    public const string CoreDll = "GamepadMouseBar.Core.dll";

    /// <summary>Same test as the installer: a framework / dev build has GamepadMouseBar.dll next to the exe.</summary>
    public static bool IsSingleFileLayout(string baseDir)
    {
        try { return !File.Exists(Path.Combine(baseDir, AppDll)); }
        catch { return true; }
    }

    public static IReadOnlyList<string> Files(string dir, string exeName, bool singleFile) => singleFile
        ? new[] { Path.Combine(dir, exeName) }
        : new[] { Path.Combine(dir, exeName), Path.Combine(dir, AppDll), Path.Combine(dir, CoreDll) };

    /// <summary>Null when any part is unknown (missing / unreadable file): "unknown", never "differs".</summary>
    public static byte[]? Combine(IReadOnlyList<byte[]?> fileHashes)
    {
        if (fileHashes.Count == 0) return null;
        var all = new byte[fileHashes.Count * 32];
        for (int i = 0; i < fileHashes.Count; i++)
        {
            if (fileHashes[i] is not { Length: 32 } h) return null;
            h.CopyTo(all, i * 32);
        }
        return SHA256.HashData(all);
    }

    public static byte[]? Compute(FileHashCache cache, IReadOnlyList<string> files) =>
        Combine(files.Select(cache.TryHash).ToArray());

    /// <summary>What a revision-1 service reports in its Ping reply: the first 4 bytes, little-endian.</summary>
    public static uint ShortId(byte[] hash) => BinaryPrimitives.ReadUInt32LittleEndian(hash);

    public static string ShortHex(uint id) => id.ToString("x8", CultureInfo.InvariantCulture);
    public static string ShortHex(byte[]? hash) => hash == null ? "unknown" : ShortHex(ShortId(hash));
    public static string Hex(byte[]? hash) => hash == null ? "" : Convert.ToHexString(hash).ToLowerInvariant();
}

/// <summary>
/// SHA-256 per file, cached by (path, size, last write time) so the periodic check doesn't rehash a
/// ~70 MB single-file exe. Never throws: a missing / unreadable file is null (unknown). Thread-safe.
/// </summary>
public sealed class FileHashCache
{
    readonly object _gate = new();
    readonly Dictionary<string, (long Size, DateTime Mtime, byte[] Hash)> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Files actually read (tests).</summary>
    public int HashesComputed { get; private set; }

    public byte[]? TryHash(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            long size = fi.Length;
            DateTime mtime = fi.LastWriteTimeUtc;
            lock (_gate)
                if (_entries.TryGetValue(path, out var e) && e.Size == size && e.Mtime == mtime) return e.Hash;
            byte[] hash;
            // Share everything: never block the installer (or the running exe's own loader).
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                hash = SHA256.HashData(fs);
            lock (_gate)
            {
                _entries[path] = (size, mtime, hash);
                HashesComputed++;
            }
            return hash;
        }
        catch { return null; }
    }
}

public enum ServiceProbeOutcome
{
    /// <summary>No pipe (worker not started / service not running).</summary>
    NotRunning,
    /// <summary>Transport error, timeout, or a reply that is not ours.</summary>
    Unreachable,
    /// <summary>Answered BadVersion / another frame version: reinstall needed.</summary>
    Incompatible,
    /// <summary>Answered BadFrame / Forbidden to a valid Ping.</summary>
    Rejected,
    /// <summary>Alive, revision 0: a service from before build ids. Compare files instead.</summary>
    Legacy,
    /// <summary>Alive, revision ≥ 1, build id not computed yet (worker just started).</summary>
    Pending,
    /// <summary>Alive and reported its build id.</summary>
    Identified,
}

public readonly record struct ServiceProbe(ServiceProbeOutcome Outcome, byte Revision = 0, uint BuildId = 0, bool OnSecureDesktop = false)
{
    /// <summary>A successful Ping reply: the worker process is alive and serving the pipe.</summary>
    public bool WorkerAlive => Outcome is ServiceProbeOutcome.Legacy or ServiceProbeOutcome.Pending
        or ServiceProbeOutcome.Identified or ServiceProbeOutcome.Incompatible;
    public bool Compatible => Outcome is ServiceProbeOutcome.Legacy or ServiceProbeOutcome.Pending or ServiceProbeOutcome.Identified;

    public override string ToString() => Outcome switch
    {
        ServiceProbeOutcome.Identified => "alive rev " + Revision + " build " + BuildIdentity.ShortHex(BuildId),
        ServiceProbeOutcome.Pending => "alive rev " + Revision + " (build id pending)",
        ServiceProbeOutcome.Legacy => "alive (legacy, no build id)",
        _ => Outcome.ToString(),
    };
}

/// <summary>
/// Health probe results over time. Owned by the health monitor thread (not thread-safe). Unknown
/// (no probe yet) never counts against the service, so the secure-desktop path behaves exactly as
/// before until a probe has actually failed.
/// </summary>
public sealed class ServiceHealthTracker
{
    /// <summary>Consecutive failed probes (SCM says Running) before the worker counts as not responding.</summary>
    public const int DeadAfterFailures = 2;

    public ServiceProbe? Last { get; private set; }
    public int ConsecutiveFailures { get; private set; }

    /// <summary>The last alive probe's identity (Identified only), kept across a single failure.</summary>
    public ServiceProbe? LastIdentity { get; private set; }

    public void OnProbe(ServiceProbe p)
    {
        Last = p;
        if (p.WorkerAlive)
        {
            ConsecutiveFailures = 0;
            LastIdentity = p.Outcome == ServiceProbeOutcome.Identified ? p : null;
        }
        else ConsecutiveFailures++;
    }

    /// <summary>Service not installed / stopped: nothing to probe, forget what we knew.</summary>
    public void Reset()
    {
        Last = null;
        LastIdentity = null;
        ConsecutiveFailures = 0;
    }

    /// <summary>Null = unknown (no probe yet, or only one failure so far).</summary>
    public bool? WorkerAlive =>
        Last == null ? null
        : ConsecutiveFailures >= DeadAfterFailures ? false
        : Last.Value.WorkerAlive ? true : null;
    public bool Incompatible => Last?.Outcome == ServiceProbeOutcome.Incompatible;

    /// <summary>PauseMonitor: SCM Running AND not known broken (incompatible, or the worker not answering).</summary>
    public bool CanServeSecureDesktop(bool scmRunning) => scmRunning && !Incompatible && ConsecutiveFailures < DeadAfterFailures;
}

/// <summary>
/// "The service speaks another protocol" flag, set by a BadVersion reply on the input route or by a
/// probe, cleared by any compatible reply on either path: never latched until an app restart.
/// Routing back-off (InputRouter.IncompatibleHoldSeconds) is separate and unchanged. Thread-safe.
/// </summary>
public sealed class ServiceIncompatibilityLatch
{
    int _active;

    public bool Active => Volatile.Read(ref _active) == 1;

    /// <summary>True when it was not set before (log once).</summary>
    public bool Set() => Interlocked.Exchange(ref _active, 1) == 0;

    /// <summary>True when it was set before (log the recovery).</summary>
    public bool Clear() => Interlocked.Exchange(ref _active, 0) == 1;

    /// <summary>Returns +1 when newly set, -1 when cleared, 0 otherwise. Transport failures change nothing.</summary>
    public int OnProbe(ServiceProbeOutcome o) =>
        o == ServiceProbeOutcome.Incompatible ? (Set() ? 1 : 0)
        : o is ServiceProbeOutcome.Legacy or ServiceProbeOutcome.Pending or ServiceProbeOutcome.Identified ? (Clear() ? -1 : 0)
        : 0;
}

/// <summary>When the health monitor checks next.</summary>
public static class ServiceHealthSchedule
{
    public const double StartDelaySeconds = 2;
    public const double NormalSeconds = 45;
    /// <summary>Incompatible, failing, or a build id still pending: re-probe sooner.</summary>
    public const double ReprobeSeconds = 15;
    /// <summary>After an update / manual reinstall: let the worker come up, then look again.</summary>
    public const double AfterChangeSeconds = 4;

    public static double NextDelay(InputServiceState scm, ServiceHealthTracker t)
    {
        if (scm == InputServiceState.NotInstalled) return NormalSeconds;
        if (t.Incompatible || t.ConsecutiveFailures > 0 || t.Last?.Outcome == ServiceProbeOutcome.Pending) return ReprobeSeconds;
        if (scm is InputServiceState.Starting or InputServiceState.Stopping) return ReprobeSeconds;
        return NormalSeconds;
    }
}

public enum ServiceSyncState { Unknown, InSync, Differs }

public static class ServiceVersionCompare
{
    /// <param name="appHash">This app's <see cref="BuildIdentity"/>.</param>
    /// <param name="installedHash">The installed copy's, computed with the same layout as the app (null: unknown / missing).</param>
    /// <param name="workerIdentity">The running worker's Ping identity (Identified only), if any.</param>
    public static ServiceSyncState Compare(byte[]? appHash, byte[]? installedHash, ServiceProbe? workerIdentity)
    {
        if (appHash == null) return ServiceSyncState.Unknown;
        bool fileKnown = installedHash != null;
        bool fileSame = fileKnown && appHash.AsSpan().SequenceEqual(installedHash);
        if (workerIdentity is { Outcome: ServiceProbeOutcome.Identified } w)
        {
            // The worker reports what it is actually running: an old worker still up after the files
            // changed is out of date too.
            if (w.BuildId != BuildIdentity.ShortId(appHash)) return ServiceSyncState.Differs;
            return fileKnown && !fileSame ? ServiceSyncState.Differs : ServiceSyncState.InSync;
        }
        return !fileKnown ? ServiceSyncState.Unknown : fileSame ? ServiceSyncState.InSync : ServiceSyncState.Differs;
    }
}

public enum InputServiceHealth
{
    NotInstalled, Stopped, Starting, Stopping, Unknown,
    /// <summary>The elevated instance is replacing the service binary right now.</summary>
    Updating,
    /// <summary>The service answered with another protocol version.</summary>
    Incompatible,
    /// <summary>The installed / running service is another build than this app.</summary>
    OutOfDate,
    /// <summary>SCM says Running, but the worker doesn't answer Ping.</summary>
    NotResponding,
    /// <summary>Running; build not verified (yet).</summary>
    Running,
    /// <summary>Running, answering, same build as this app.</summary>
    Synced,
}

public static class InputServiceHealthPolicy
{
    public static InputServiceHealth Evaluate(InputServiceState scm, bool updating, bool incompatible, ServiceSyncState sync, bool? workerAlive)
    {
        if (scm == InputServiceState.NotInstalled) return InputServiceHealth.NotInstalled;
        if (updating) return InputServiceHealth.Updating;
        if (incompatible) return InputServiceHealth.Incompatible;
        if (sync == ServiceSyncState.Differs) return InputServiceHealth.OutOfDate;
        switch (scm)
        {
            case InputServiceState.Stopped: return InputServiceHealth.Stopped;
            case InputServiceState.Starting: return InputServiceHealth.Starting;
            case InputServiceState.Stopping: return InputServiceHealth.Stopping;
            case InputServiceState.Unknown: return InputServiceHealth.Unknown;
        }
        if (workerAlive == false) return InputServiceHealth.NotResponding;
        return sync == ServiceSyncState.InSync ? InputServiceHealth.Synced : InputServiceHealth.Running;
    }

    /// <summary>
    /// What InputServiceInstaller.Status() reports (tray, console, pc_status service_state): the live
    /// SCM state combined with InputServiceMonitor's last background check. The worker's liveness only
    /// counts if the monitor saw the service running too; sync is meaningless without a service.
    /// </summary>
    public static InputServiceStatus Status(InputServiceState scm, InputServiceState monitorScm, ServiceSyncState monitorSync,
        bool? monitorWorkerAlive, bool updating, bool incompatible)
    {
        bool? alive = monitorScm == InputServiceState.Running && scm == InputServiceState.Running ? monitorWorkerAlive : null;
        var health = Evaluate(scm, updating, incompatible, scm == InputServiceState.NotInstalled ? ServiceSyncState.Unknown : monitorSync, alive);
        return new InputServiceStatus(scm, health, NeedsUpdate(health));
    }

    /// <summary>"Reinstall / update" is the fix (the tray / console offer it).</summary>
    public static bool NeedsUpdate(InputServiceHealth h) => h is InputServiceHealth.Incompatible or InputServiceHealth.OutOfDate;
}

public enum AutoSyncDecision
{
    Update,
    SkipNotInstalled,
    SkipSelfIsService,
    SkipUnknown,
    SkipInSync,
    /// <summary>Standard instance: only report "out of date"; the manual Reinstall stays the path.</summary>
    SkipNotElevated,
    /// <summary>UAC prompt / lock screen up: the service may be what is clicking it. Try later.</summary>
    DeferSecureDesktop,
    /// <summary>A manual install / uninstall (or another sync) is running.</summary>
    DeferBusy,
    DeferTransition,
    SkipTriedThisRun,
    SkipBackoff,
    SkipGaveUp,
}

public readonly record struct AutoSyncInput(
    bool Elevated, InputServiceState Scm, bool RunningFromInstallDir, ServiceSyncState Sync,
    string Key, bool SecureDesktop, bool Busy);

/// <summary>Persisted across launches (admin-only folder): the last attempted (app, installed, worker) combination.</summary>
public sealed record AutoSyncRecord(string Key, int Attempts, DateTime LastAttemptUtc, string LastResult);

/// <summary>
/// Elevated silent auto-sync of an already installed, out-of-date service. Loop guard: one attempt
/// per distinct combination per process, and across launches at most <see cref="MaxAttempts"/> per
/// combination with a growing pause in between, so a failing update can't stop / start the service on
/// every launch. A successful update changes the combination (installed == app), so the counter
/// only ever accumulates for a combination that keeps coming back.
/// </summary>
public static class ServiceAutoSyncPolicy
{
    public const int MaxAttempts = 3;
    static readonly TimeSpan[] Backoff = { TimeSpan.FromMinutes(15), TimeSpan.FromHours(4) };

    /// <summary>Identifies what would be replaced by what. Unknown parts are "?".</summary>
    public static string Key(byte[]? appHash, byte[]? installedHash, ServiceProbe? worker) =>
        "app=" + (appHash == null ? "?" : BuildIdentity.Hex(appHash)) +
        ";installed=" + (installedHash == null ? "?" : BuildIdentity.Hex(installedHash)) +
        ";worker=" + (worker is { Outcome: ServiceProbeOutcome.Identified } w ? BuildIdentity.ShortHex(w.BuildId) : "?");

    public static TimeSpan BackoffAfter(int attempts) => Backoff[Math.Clamp(attempts - 1, 0, Backoff.Length - 1)];

    public static AutoSyncDecision Decide(in AutoSyncInput i, AutoSyncRecord? record, IReadOnlySet<string> triedThisRun, DateTime nowUtc)
    {
        if (i.Scm == InputServiceState.NotInstalled) return AutoSyncDecision.SkipNotInstalled; // never installs
        if (i.RunningFromInstallDir) return AutoSyncDecision.SkipSelfIsService;
        if (i.Sync == ServiceSyncState.Unknown) return AutoSyncDecision.SkipUnknown;
        if (i.Sync == ServiceSyncState.InSync) return AutoSyncDecision.SkipInSync;
        if (!i.Elevated) return AutoSyncDecision.SkipNotElevated;
        if (i.Scm is InputServiceState.Unknown or InputServiceState.Starting or InputServiceState.Stopping) return AutoSyncDecision.DeferTransition;
        if (i.SecureDesktop) return AutoSyncDecision.DeferSecureDesktop;
        if (i.Busy) return AutoSyncDecision.DeferBusy;
        if (triedThisRun.Contains(i.Key)) return AutoSyncDecision.SkipTriedThisRun;
        if (record != null && record.Key == i.Key && record.Attempts > 0)
        {
            if (record.Attempts >= MaxAttempts) return AutoSyncDecision.SkipGaveUp;
            // A last attempt "in the future" (clock moved back a lot) doesn't block forever.
            bool clockSane = record.LastAttemptUtc <= nowUtc + TimeSpan.FromDays(1);
            if (clockSane && nowUtc < record.LastAttemptUtc + BackoffAfter(record.Attempts)) return AutoSyncDecision.SkipBackoff;
        }
        return AutoSyncDecision.Update;
    }

    /// <summary>The record written BEFORE an attempt starts (a crash mid-update still counts).</summary>
    public static AutoSyncRecord BeginAttempt(AutoSyncRecord? record, string key, DateTime nowUtc) =>
        new(key, record != null && record.Key == key ? record.Attempts + 1 : 1, nowUtc, "started");

    public static AutoSyncRecord Finish(AutoSyncRecord started, string result) => started with { LastResult = result };

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string Serialize(AutoSyncRecord r) => JsonSerializer.Serialize(r, Json);

    /// <summary>Null on anything unreadable (treated as "no record": at most one more attempt this run).</summary>
    public static AutoSyncRecord? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var r = JsonSerializer.Deserialize<AutoSyncRecord>(json);
            return r is { Key: not null } && r.Attempts >= 0 ? r : null;
        }
        catch { return null; }
    }
}

/// <summary>What the tray / console show: SCM state, health, and whether "Reinstall / update" is the fix.</summary>
public readonly record struct InputServiceStatus(InputServiceState State, InputServiceHealth Health, bool NeedsUpdate);

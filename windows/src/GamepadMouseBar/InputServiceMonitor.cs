using System.Reflection;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>This build's identity (the same <see cref="BuildIdentity"/> the worker reports).</summary>
internal static class AppBuild
{
    /// <summary>"2.0.1+&lt;git commit&gt;": the SDK appends SourceRevisionId when built inside a git checkout.</summary>
    public static string InformationalVersion { get; } =
        typeof(AppBuild).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public static string ExePath => Environment.ProcessPath ?? "";
    public static bool SingleFile { get; } = BuildIdentity.IsSingleFileLayout(AppContext.BaseDirectory);

    /// <summary>The app's own identity files (exe, plus the two dlls of a framework / dev build).</summary>
    public static IReadOnlyList<string> SelfFiles()
    {
        string exe = ExePath;
        return exe.Length == 0 ? Array.Empty<string>()
            : BuildIdentity.Files(Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory, Path.GetFileName(exe), SingleFile);
    }

    /// <summary>The installed copy's files, in this app's layout: "would an install from here change anything?"</summary>
    public static IReadOnlyList<string> InstalledFiles() =>
        BuildIdentity.Files(InputServiceInstaller.InstallDir, InputServicePaths.ExeName, SingleFile);
}

/// <summary>
/// Background health check of the SYSTEM input service (audit P0-3). Runs on its own thread with its
/// own pipe connection, so it never blocks the cursor / UI thread and never touches the injector's
/// RouteGate, Router or service back-off. Checks at start (after a short delay), every
/// <see cref="ServiceHealthSchedule.NormalSeconds"/> s, sooner while incompatible / failing, and on
/// request (resume from sleep, secure desktop appearing, manual install / uninstall).
/// Per check: SCM state → Ping (worker alive? revision, build id) → content-hash comparison →
/// health state; an elevated instance then may silently update an out-of-date installed service.
/// </summary>
internal static class InputServiceMonitor
{
    public sealed record Snapshot(InputServiceState Scm, ServiceSyncState Sync, bool? WorkerAlive, bool CanServeSecureDesktop, ServiceProbe? Probe)
    {
        public static readonly Snapshot Initial = new(InputServiceState.Unknown, ServiceSyncState.Unknown, null, true, null);
    }

    static readonly AutoResetEvent Kick = new(false);
    static readonly ManualResetEvent StopEvent = new(false);
    static readonly FileHashCache Hashes = new();
    static readonly ServiceHealthTracker Tracker = new();       // monitor thread only
    static readonly HashSet<string> TriedThisRun = new();       // monitor thread only
    static readonly byte[] Reply = new byte[InputServiceProtocol.ResponseSize];
    static InputServiceClient? _client;                         // monitor thread only
    static volatile Snapshot _snapshot = Snapshot.Initial;
    static volatile bool _updating;
    static volatile string _kickReason = "";
    static int _started;
    static string _lastHealth = "", _lastDecision = "", _lastProbe = "";
    static bool _identityLogged;

    public static Snapshot Current => _snapshot;
    /// <summary>The elevated instance is replacing the service binary right now.</summary>
    public static bool Updating => _updating;

    /// <summary>
    /// PauseMonitor: SCM Running is not enough — not while an update runs, not when the last probes
    /// say incompatible / not answering. Unknown (no probe yet) keeps the old behaviour (trust SCM).
    /// </summary>
    public static bool CanServeSecureDesktop => !_updating && _snapshot.CanServeSecureDesktop;

    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        new Thread(Loop) { IsBackground = true, Name = "GMB-ServiceHealth", Priority = ThreadPriority.BelowNormal }.Start();
    }

    /// <summary>Any thread: check now (coalesced).</summary>
    public static void Request(string reason)
    {
        _kickReason = reason;
        try { Kick.Set(); } catch (ObjectDisposedException) { }
    }

    public static void Stop()
    {
        try { StopEvent.Set(); } catch (ObjectDisposedException) { }
    }

    static void Loop()
    {
        if (StopEvent.WaitOne(TimeSpan.FromSeconds(ServiceHealthSchedule.StartDelaySeconds))) return;
        string reason = "start";
        var handles = new WaitHandle[] { StopEvent, Kick };
        while (true)
        {
            double delay;
            try { delay = Check(reason); }
            catch (Exception ex)
            {
                Logger.Write("input service health check failed: " + ex.Message);
                delay = ServiceHealthSchedule.ReprobeSeconds;
            }
            int which = WaitHandle.WaitAny(handles, TimeSpan.FromSeconds(delay));
            if (which == 0) break;
            reason = which == 1 ? (_kickReason.Length > 0 ? _kickReason : "request") : "periodic";
        }
        _client?.Dispose();
    }

    /// <summary>One health check. Returns the delay before the next one (seconds).</summary>
    static double Check(string reason)
    {
        var scm = InputServiceInstaller.QueryState();
        ServiceProbe? probe = null;
        if (scm == InputServiceState.Running && !_updating)
        {
            probe = Ping();
            Tracker.OnProbe(probe.Value);
            InputInjector.OnHealthProbe(probe.Value);
        }
        else
        {
            // Not installed / stopped / in transition: no worker to ask.
            Tracker.Reset();
            _client?.Close();
        }

        byte[]? app = BuildIdentity.Compute(Hashes, AppBuild.SelfFiles());
        byte[]? installed = scm == InputServiceState.NotInstalled ? null : BuildIdentity.Compute(Hashes, AppBuild.InstalledFiles());
        var sync = scm == InputServiceState.NotInstalled ? ServiceSyncState.Unknown
            : ServiceVersionCompare.Compare(app, installed, Tracker.LastIdentity);
        if (!_identityLogged)
        {
            _identityLogged = true;
            Logger.Write("build: " + AppBuild.InformationalVersion + " id=" + BuildIdentity.ShortHex(app) + (AppBuild.SingleFile ? " (single-file)" : " (framework build)"));
        }
        Publish(scm, sync);

        string probeText = probe?.ToString() ?? "-";
        if (probeText != _lastProbe && probe != null)
            Logger.Write("input service probe (" + reason + "): " + probeText + (Tracker.ConsecutiveFailures > 0 ? " failures=" + Tracker.ConsecutiveFailures : ""));
        _lastProbe = probeText;
        LogHealth(scm, sync, app, installed);

        // After an update attempt: give the (new or restored) worker a moment, then look again.
        if (scm != InputServiceState.NotInstalled && MaybeAutoSync(scm, sync, app, installed)) return ServiceHealthSchedule.AfterChangeSeconds;
        return ServiceHealthSchedule.NextDelay(scm, Tracker);
    }

    static void Publish(InputServiceState scm, ServiceSyncState sync)
    {
        _snapshot = new Snapshot(scm, sync, Tracker.WorkerAlive, Tracker.CanServeSecureDesktop(scm == InputServiceState.Running), Tracker.Last);
        InputServiceInstaller.InvalidateStatus();
    }

    /// <summary>One Ping on the monitor's own connection; a stale connection (worker restarted) is retried once.</summary>
    static ServiceProbe Ping()
    {
        var client = _client ??= new InputServiceClient();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool wasConnected = client.Connected;
            if (client.TryPingRaw(Reply, out uint seq, out string error))
            {
                var p = InputServiceProtocol.ClassifyPingReply(Reply, seq);
                if (!p.Compatible) client.Close(); // the worker disconnects after rejecting a frame anyway
                return p;
            }
            if (!wasConnected)
                return new ServiceProbe(error == InputServiceClient.NotRunningMessage ? ServiceProbeOutcome.NotRunning : ServiceProbeOutcome.Unreachable);
        }
        return new ServiceProbe(ServiceProbeOutcome.Unreachable);
    }

    static void LogHealth(InputServiceState scm, ServiceSyncState sync, byte[]? app, byte[]? installed)
    {
        bool? alive = scm == InputServiceState.Running ? Tracker.WorkerAlive : null;
        var health = InputServiceHealthPolicy.Evaluate(scm, _updating, InputInjector.ServiceIncompatible, sync, alive);
        string text = health + " (scm " + scm + ", sync " + sync + ", app " + BuildIdentity.ShortHex(app) + ", installed " + BuildIdentity.ShortHex(installed)
            + (Tracker.LastIdentity is { } w ? ", worker " + BuildIdentity.ShortHex(w.BuildId) : "") + ")";
        if (text == _lastHealth) return;
        _lastHealth = text;
        Logger.Write("input service health: " + text);
    }

    /// <summary>True when an update was attempted (whatever the outcome).</summary>
    static bool MaybeAutoSync(InputServiceState scm, ServiceSyncState sync, byte[]? app, byte[]? installed)
    {
        string key = ServiceAutoSyncPolicy.Key(app, installed, Tracker.LastIdentity);
        var input = new AutoSyncInput(
            Elevated: ElevationHelper.IsElevated,
            Scm: scm,
            RunningFromInstallDir: AppBuild.ExePath.Length == 0 || InputServicePaths.IsInside(AppBuild.ExePath, InputServiceInstaller.InstallDir),
            Sync: sync,
            Key: key,
            SecureDesktop: PauseMonitor.IsSecureDesktopActive(),
            Busy: InputServiceInstaller.Busy);
        // Only an out-of-date, elevated case needs the persisted record.
        var record = sync == ServiceSyncState.Differs && input.Elevated ? InputServiceInstaller.ReadAutoSyncRecord() : null;
        var decision = ServiceAutoSyncPolicy.Decide(input, record, TriedThisRun, DateTime.UtcNow);
        string text = decision + " [" + key + "]" + (record != null && record.Key == key ? " attempts=" + record.Attempts + " last=" + record.LastResult : "");
        if (text != _lastDecision)
        {
            _lastDecision = text;
            Logger.Write("input service auto-sync decision: " + text);
        }
        if (decision != AutoSyncDecision.Update) return false;

        // Loop guard: counted per process and persisted BEFORE anything is stopped.
        TriedThisRun.Add(key);
        var started = ServiceAutoSyncPolicy.BeginAttempt(record, key, DateTime.UtcNow);
        if (!InputServiceInstaller.WriteAutoSyncRecord(started))
            Logger.Write("input service auto-sync: attempt record not saved; still at most one attempt in this run");
        Logger.Write("input service auto-sync: updating the installed service " + BuildIdentity.ShortHex(installed) + " -> " + BuildIdentity.ShortHex(app)
            + " (attempt " + started.Attempts + "/" + ServiceAutoSyncPolicy.MaxAttempts + ")");
        _updating = true;
        Publish(scm, sync);
        int code;
        string detail;
        try { code = InputServiceInstaller.AutoSyncHere(out detail); }
        finally { _updating = false; }
        InputServiceInstaller.WriteAutoSyncRecord(ServiceAutoSyncPolicy.Finish(started, code == 0 ? "ok" : "error " + code + ": " + detail));
        Logger.Write("input service auto-sync: " + (code == 0 ? "done: " : "failed (" + code + "): ") + detail);
        Tracker.Reset();
        _client?.Close();
        Publish(InputServiceInstaller.QueryState(), ServiceSyncState.Unknown);
        return true;
    }
}

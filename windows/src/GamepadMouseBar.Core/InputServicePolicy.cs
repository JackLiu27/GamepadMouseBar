using System.Globalization;
using System.Text.RegularExpressions;

namespace GamepadMouseBar.Core;

// Pure logic of the optional SYSTEM input service (InputService*.cs in the app): pipe security,
// client routing, retry back-off, worker supervision, command line, install paths and UI text.

public enum IntegrityLevel { Untrusted = 0, Low = 0x1000, Medium = 0x2000, MediumPlus = 0x2100, High = 0x3000, System = 0x4000 }

/// <summary>
/// Security descriptor of \\.\pipe\GamepadMouseBarInputService.
/// <list type="bullet">
/// <item>Owner SYSTEM: the client refuses a pipe with any other owner, so a user process that
/// squats the name (service stopped) never receives input. Only SYSTEM can set that owner.</item>
/// <item>Protected DACL, no inheritance: SYSTEM full control (only SYSTEM can create instances);
/// BUILTIN\Administrators (elevated app) and the interactive user of the worker's session
/// (non-elevated app: standard user or filtered admin token) get read / write data only. No
/// FILE_CREATE_PIPE_INSTANCE, WRITE_DAC or WRITE_OWNER for them. Everyone, Authenticated Users,
/// INTERACTIVE, Anonymous, other users and AppContainers are not listed, so they are denied.</item>
/// <item>Mandatory label Medium, no-write-up + no-read-up: Low / Untrusted processes (sandboxed
/// browser renderers, Protected Mode, low-IL tools) can't open it even as the same user.</item>
/// </list>
/// The worker also rejects clients from another session and the pipe rejects remote clients.
/// </summary>
public static class InputPipeSecurity
{
    public const uint FileReadData = 0x0001;
    public const uint FileWriteData = 0x0002;
    /// <summary>Same bit as FILE_APPEND_DATA: GENERIC_WRITE on a pipe includes it, so clients never get GENERIC_WRITE.</summary>
    public const uint FileCreatePipeInstance = 0x0004;
    public const uint FileReadEa = 0x0008;
    public const uint FileWriteEa = 0x0010;
    public const uint FileReadAttributes = 0x0080;
    public const uint FileWriteAttributes = 0x0100;
    public const uint Delete = 0x00010000;
    public const uint ReadControl = 0x00020000;
    public const uint WriteDac = 0x00040000;
    public const uint WriteOwner = 0x00080000;
    public const uint Synchronize = 0x00100000;
    public const uint FileAllAccess = 0x001F01FF;

    /// <summary>What the client opens the pipe with, and all a non-SYSTEM principal is granted (0x120083).</summary>
    public const uint ClientAccess = FileReadData | FileWriteData | FileReadAttributes | ReadControl | Synchronize;

    public const string SystemSid = "S-1-5-18";
    public const string AdministratorsSid = "S-1-5-32-544";

    static readonly Regex UserSidPattern = new(@"^S-1-(5-21|12-1)(-[0-9]{1,10}){1,14}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Only real user accounts (local / domain / Microsoft account S-1-5-21-…, Entra ID S-1-12-1-…).
    /// Well-known groups (Everyone, Users, INTERACTIVE …) and anything that could inject SDDL are refused.
    /// </summary>
    public static bool IsValidUserSid(string? sid) => sid != null && UserSidPattern.IsMatch(sid);

    /// <param name="sessionUserSid">The interactive user of the worker's session, or null when nobody is logged on.</param>
    public static string BuildSddl(string? sessionUserSid)
    {
        string rights = "0x" + ClientAccess.ToString("x", CultureInfo.InvariantCulture);
        string user = IsValidUserSid(sessionUserSid) ? "(A;;" + rights + ";;;" + sessionUserSid + ")" : "";
        return "O:SYG:SYD:P(A;;FA;;;SY)(A;;" + rights + ";;;BA)" + user + "S:(ML;;NWNR;;;ME)";
    }

    public readonly record struct Ace(string Type, uint Rights, string Sid);
    public readonly record struct Label(IntegrityLevel Level, bool NoWriteUp, bool NoReadUp);
    public sealed record Descriptor(string Owner, bool DaclProtected, IReadOnlyList<Ace> Dacl, Label? MandatoryLabel);

    static readonly Dictionary<string, string> SidAliases = new(StringComparer.Ordinal)
    {
        ["SY"] = SystemSid, ["BA"] = AdministratorsSid, ["WD"] = "S-1-1-0", ["AU"] = "S-1-5-11",
        ["IU"] = "S-1-5-4", ["AN"] = "S-1-5-7", ["BU"] = "S-1-5-32-545", ["AC"] = "S-1-15-2-1",
    };

    static readonly Dictionary<string, IntegrityLevel> LabelAliases = new(StringComparer.Ordinal)
    {
        ["LW"] = IntegrityLevel.Low, ["ME"] = IntegrityLevel.Medium, ["MP"] = IntegrityLevel.MediumPlus,
        ["HI"] = IntegrityLevel.High, ["SI"] = IntegrityLevel.System,
    };

    /// <summary>Minimal SDDL reader for the descriptors built here (owner, D:, S: with simple ACEs).</summary>
    public static Descriptor Parse(string sddl)
    {
        string owner = "";
        bool isProtected = false;
        var dacl = new List<Ace>();
        Label? label = null;
        var m = Regex.Match(sddl, @"O:([A-Z]{2}|S-[0-9-]+)");
        if (m.Success) owner = Sid(m.Groups[1].Value);
        int d = sddl.IndexOf("D:", StringComparison.Ordinal);
        int s = sddl.IndexOf("S:", StringComparison.Ordinal);
        if (d >= 0)
        {
            string part = sddl[(d + 2)..(s > d ? s : sddl.Length)];
            isProtected = part.StartsWith('P');
            foreach (Match a in Regex.Matches(part, @"\(([^)]*)\)"))
            {
                var f = a.Groups[1].Value.Split(';');
                if (f.Length != 6) throw new FormatException("bad ACE " + a.Value);
                dacl.Add(new Ace(f[0], Rights(f[2]), Sid(f[5])));
            }
        }
        if (s >= 0)
        {
            foreach (Match a in Regex.Matches(sddl[(s + 2)..], @"\(([^)]*)\)"))
            {
                var f = a.Groups[1].Value.Split(';');
                if (f.Length != 6 || f[0] != "ML") continue;
                if (!LabelAliases.TryGetValue(f[5], out var level)) throw new FormatException("bad label " + f[5]);
                label = new Label(level, f[2].Contains("NW", StringComparison.Ordinal), f[2].Contains("NR", StringComparison.Ordinal));
            }
        }
        return new Descriptor(owner, isProtected, dacl, label);
    }

    static string Sid(string s) => SidAliases.TryGetValue(s, out var full) ? full : s;

    static uint Rights(string r)
    {
        if (r == "FA") return FileAllAccess;
        if (r.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.Parse(r[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        throw new FormatException("unsupported rights " + r);
    }

    const uint WriteMask = FileWriteData | FileCreatePipeInstance | FileWriteEa | FileWriteAttributes | Delete | WriteDac | WriteOwner;
    const uint ReadMask = FileReadData | FileReadEa | FileReadAttributes;

    /// <summary>
    /// Model of the kernel access check for this descriptor: the mandatory label first (a caller below
    /// the label's level loses write / read rights), then the allow-only DACL.
    /// </summary>
    public static bool AccessCheck(string sddl, IReadOnlyCollection<string> tokenSids, IntegrityLevel integrity, uint desired)
    {
        var sd = Parse(sddl);
        if (sd.MandatoryLabel is Label l && integrity < l.Level)
        {
            if (l.NoWriteUp && (desired & WriteMask) != 0) return false;
            if (l.NoReadUp && (desired & ReadMask) != 0) return false;
        }
        uint granted = 0;
        foreach (var ace in sd.Dacl)
            if (ace.Type == "A" && tokenSids.Contains(ace.Sid)) granted |= ace.Rights;
        return (granted & desired) == desired;
    }
}

public enum InputRoute { Local, Service }

/// <summary>Exponential retry delay with a cap. Not thread-safe.</summary>
public sealed class RetryBackoff
{
    public RetryBackoff(double initialSeconds, double maxSeconds)
    {
        InitialSeconds = initialSeconds;
        MaxSeconds = maxSeconds;
    }

    public double InitialSeconds { get; }
    public double MaxSeconds { get; }
    public int Failures { get; private set; }
    public double NextAttemptAt { get; private set; } = double.NegativeInfinity;

    public bool CanAttempt(double now) => now >= NextAttemptAt;

    /// <summary>Records a failure; returns the delay before the next attempt.</summary>
    public double Fail(double now)
    {
        Failures++;
        double delay = Math.Min(MaxSeconds, InitialSeconds * Math.Pow(2, Math.Min(Failures - 1, 30)));
        NextAttemptAt = now + delay;
        return delay;
    }

    /// <summary>No attempt before now + seconds (independent of the failure count).</summary>
    public void Hold(double now, double seconds) => NextAttemptAt = Math.Max(NextAttemptAt, now + seconds);

    public void Reset()
    {
        Failures = 0;
        NextAttemptAt = double.NegativeInfinity;
    }
}

/// <summary>
/// Mouse Mode injection route. Local SendInput is the fast path. The SYSTEM service is used only when
/// the secure desktop (UAC / lock screen) is the input desktop, or right after local SendInput failed
/// (UIPI: an elevated window in front), and only while the service is not in its retry back-off. With
/// the service missing this always answers Local, which is exactly the behaviour without the feature.
/// </summary>
public static class InputRouting
{
    public static InputRoute Decide(bool secureDesktop, bool localBlocked, bool serviceUsable) =>
        serviceUsable && (secureDesktop || localBlocked) ? InputRoute.Service : InputRoute.Local;
}

/// <summary>Routing state for <see cref="InputRouting"/>. Not thread-safe: the injector locks.</summary>
public sealed class InputRouter
{
    /// <summary>After local SendInput failed, the service is used this long before local is tried again.</summary>
    public const double LocalRetrySeconds = 0.5;
    /// <summary>Connect / send failures: 1 s, 2 s, 4 s … 30 s between attempts.</summary>
    public const double ServiceRetryInitialSeconds = 1, ServiceRetryMaxSeconds = 30;
    /// <summary>The service speaks another protocol version (app updated, service not reinstalled).</summary>
    public const double IncompatibleHoldSeconds = 60;

    double _localBlockedUntil = double.NegativeInfinity;

    public RetryBackoff Service { get; } = new(ServiceRetryInitialSeconds, ServiceRetryMaxSeconds);
    public bool SecureDesktop { get; private set; }

    /// <summary>Returns true when the value changed.</summary>
    public bool SetSecureDesktop(bool on)
    {
        if (SecureDesktop == on) return false;
        SecureDesktop = on;
        return true;
    }

    public bool LocalBlocked(double now) => now < _localBlockedUntil;
    public bool ServiceUsable(double now) => Service.CanAttempt(now);

    public InputRoute Decide(double now) => InputRouting.Decide(SecureDesktop, LocalBlocked(now), ServiceUsable(now));

    public void OnLocalBlocked(double now) => _localBlockedUntil = now + LocalRetrySeconds;
    public void OnServiceOk() => Service.Reset();
    public double OnServiceFailed(double now) => Service.Fail(now);
    public void OnServiceIncompatible(double now) { Service.Fail(now); Service.Hold(now, IncompatibleHoldSeconds); }
}

/// <summary>
/// Remembers the last auto-pause reason so an Options override is dropped when the game exits. The
/// secure desktop (UAC / lock screen) briefly hides the game: that is not an exit, so nothing is
/// recorded or cleared while it is up.
/// </summary>
public sealed class GameExitOverrideTracker
{
    string? _last;

    /// <returns>True when the Options override should be cleared now.</returns>
    public bool Update(string? autoReason, bool secureDesktop, bool manualPaused, bool anyOverride)
    {
        if (secureDesktop) return false;
        bool clear = _last != null && autoReason == null && !manualPaused && anyOverride;
        _last = autoReason;
        return clear;
    }
}

/// <summary>WTS_SESSION_* codes delivered with SERVICE_CONTROL_SESSIONCHANGE.</summary>
public enum SessionChange
{
    ConsoleConnect = 1, ConsoleDisconnect = 2, RemoteConnect = 3, RemoteDisconnect = 4,
    Logon = 5, Logoff = 6, Lock = 7, Unlock = 8, RemoteControl = 9, Create = 10, Terminate = 11
}

public enum WorkerAction { None, Start, Stop, Restart }

/// <summary>What the service does with its worker on a session event or a periodic check.</summary>
public static class WorkerSupervisorPolicy
{
    public const uint NoSession = 0xFFFFFFFF;
    /// <summary>A worker that lived at least this long counts as healthy: its exit resets the back-off.</summary>
    public const double HealthyUptimeSeconds = 10;
    /// <summary>After the worker's user logged off, wait for the next console session.</summary>
    public const double LogoffHoldSeconds = 3;
    public const double PeriodicCheckSeconds = 2;

    public static WorkerAction Reconcile(uint activeConsoleSession, bool workerAlive, uint workerSession,
        SessionChange? change = null, uint changeSession = NoSession)
    {
        // No console session (switching users / RDP took the console) or session 0: no worker.
        if (activeConsoleSession == NoSession || activeConsoleSession == 0) return workerAlive ? WorkerAction.Stop : WorkerAction.None;
        if (change == SessionChange.Logoff && workerAlive && changeSession == workerSession) return WorkerAction.Stop;
        if (!workerAlive) return WorkerAction.Start;
        if (workerSession != activeConsoleSession) return WorkerAction.Restart;
        // Someone logged on to the console session: restart so the pipe DACL names that user.
        if (change == SessionChange.Logon && changeSession == activeConsoleSession) return WorkerAction.Restart;
        return WorkerAction.None;
    }
}

public enum InputServiceCommand { None, Service, Worker, Install, Uninstall }

public readonly record struct InputServiceInvocation(InputServiceCommand Command, int? ServicePid = null);

/// <summary>Command line of the service modes. Parsed in Program.Main before any UI / mutex.</summary>
public static class InputServiceArgs
{
    public const string ServiceFlag = "--input-service";
    public const string WorkerFlag = "--input-worker";
    public const string InstallFlag = "--install-input-service";
    public const string UninstallFlag = "--uninstall-input-service";
    public const string ServicePidFlag = "--service-pid";

    public static InputServiceInvocation Parse(IReadOnlyList<string> args)
    {
        var command = InputServiceCommand.None;
        int? pid = null;
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            InputServiceCommand c =
                Eq(a, ServiceFlag) ? InputServiceCommand.Service :
                Eq(a, WorkerFlag) ? InputServiceCommand.Worker :
                Eq(a, InstallFlag) ? InputServiceCommand.Install :
                Eq(a, UninstallFlag) ? InputServiceCommand.Uninstall : InputServiceCommand.None;
            if (c != InputServiceCommand.None && command == InputServiceCommand.None) command = c;
            if (Eq(a, ServicePidFlag) && i + 1 < args.Count &&
                int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int p) && p > 0)
                pid = p;
        }
        return new InputServiceInvocation(command, pid);
    }

    static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Quoted image path + flag, for CreateService / ChangeServiceConfig (unquoted paths with spaces are a classic hijack).</summary>
    public static string ServiceBinPath(string exePath) => Quote(exePath) + " " + ServiceFlag;

    public static string WorkerCommandLine(string exePath, int servicePid) =>
        Quote(exePath) + " " + WorkerFlag + " " + ServicePidFlag + " " + servicePid.ToString(CultureInfo.InvariantCulture);

    static string Quote(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || exePath.Contains('"')) throw new ArgumentException("invalid executable path", nameof(exePath));
        return "\"" + exePath + "\"";
    }
}

/// <summary>
/// Where the service lives. The installer copies the exe to an administrators-only folder under
/// Program Files: a SYSTEM service must never run an exe the user could overwrite (Downloads,
/// Desktop …), or installing it would hand that user SYSTEM. Windows paths are built with '\' because
/// Core is also tested off Windows.
/// </summary>
public static class InputServicePaths
{
    public const string ExeName = "GamepadMouseBar.exe";

    public static string InstallDir(string programFiles) => programFiles.TrimEnd('\\', '/') + @"\GamepadMouseBar\InputService";
    public static string InstalledExe(string programFiles) => InstallDir(programFiles) + @"\" + ExeName;
    public static string LogDir(string programFiles) => InstallDir(programFiles) + @"\logs";
    /// <summary>Single-file native library extraction (DOTNET_BUNDLE_EXTRACT_BASE_DIR) for the SYSTEM processes.
    /// The default for SYSTEM is under %SystemRoot%\Temp, where users can create folders.</summary>
    public static string ExtractDir(string programFiles) => InstallDir(programFiles) + @"\extract";

    public static bool SamePath(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    public static bool IsInside(string path, string dir)
    {
        string p = Normalize(path), d = Normalize(dir) + @"\";
        return p.StartsWith(d, StringComparison.OrdinalIgnoreCase);
    }

    static string Normalize(string p) => p.Replace('/', '\\').TrimEnd('\\');
}

public enum InputServiceState { NotInstalled, Stopped, Starting, Running, Stopping, Unknown }

public static class InputServiceText
{
    public static string Title(bool zh) => zh ? "安全桌面输入服务" : "Secure Desktop Input Service";

    public static string State(InputServiceState s, bool zh) => s switch
    {
        InputServiceState.NotInstalled => zh ? "未安装" : "Not installed",
        InputServiceState.Stopped => zh ? "已停止" : "Stopped",
        InputServiceState.Starting => zh ? "正在启动" : "Starting",
        InputServiceState.Running => zh ? "运行中" : "Running",
        InputServiceState.Stopping => zh ? "正在停止" : "Stopping",
        _ => zh ? "未知" : "Unknown",
    };

    /// <summary>Tray submenu header, e.g. "Secure Desktop Input Service: Running".</summary>
    public static string MenuLabel(InputServiceState s, bool zh) => Title(zh) + (zh ? "：" : ": ") + State(s, zh);

    public static string Detail(InputServiceState s, bool zh, bool needsUpdate)
    {
        if (needsUpdate && s != InputServiceState.NotInstalled)
            return zh ? "服务版本与本程序不同：请重新安装以更新" : "Service version differs from this app: reinstall to update";
        return s switch
        {
            InputServiceState.NotInstalled => zh
                ? "可选：让鼠标模式点击 UAC 安全桌面和锁屏（SYSTEM 服务，需要管理员安装）"
                : "Optional: lets Mouse Mode click the UAC secure desktop and the lock screen (SYSTEM service, admin install)",
            InputServiceState.Running => zh
                ? "UAC 提示和锁屏里也能用手柄点击；平时和游戏中不参与"
                : "The controller can click UAC prompts and the lock screen; idle otherwise and in games",
            _ => State(s, zh),
        };
    }

    public static string Health(InputServiceHealth h, bool zh) => h switch
    {
        InputServiceHealth.NotInstalled => State(InputServiceState.NotInstalled, zh),
        InputServiceHealth.Stopped => State(InputServiceState.Stopped, zh),
        InputServiceHealth.Starting => State(InputServiceState.Starting, zh),
        InputServiceHealth.Stopping => State(InputServiceState.Stopping, zh),
        InputServiceHealth.Updating => zh ? "正在更新" : "Updating",
        InputServiceHealth.Incompatible => zh ? "版本不兼容" : "Incompatible",
        InputServiceHealth.OutOfDate => zh ? "版本过旧" : "Out of date",
        InputServiceHealth.NotResponding => zh ? "运行中（无响应）" : "Running (not responding)",
        InputServiceHealth.Running => State(InputServiceState.Running, zh),
        InputServiceHealth.Synced => zh ? "运行中（已同步）" : "Running (up to date)",
        _ => State(InputServiceState.Unknown, zh),
    };

    /// <summary>Tray submenu header / console card title with the health state.</summary>
    public static string MenuLabel(InputServiceHealth h, bool zh) => Title(zh) + (zh ? "：" : ": ") + Health(h, zh);

    /// <param name="elevated">An elevated instance updates an out-of-date service by itself.</param>
    public static string Detail(InputServiceHealth h, bool zh, bool elevated = false) => h switch
    {
        InputServiceHealth.Updating => zh ? "正在把服务更新为本程序的版本…" : "Updating the service to this app's build…",
        InputServiceHealth.Incompatible => zh
            ? "服务使用另一种协议版本：请重新安装以更新（会自动定期重试）"
            : "The service speaks another protocol version: reinstall to update (re-checked automatically)",
        InputServiceHealth.OutOfDate => elevated
            ? (zh ? "服务版本与本程序不同：会自动更新；若未成功，请手动重新安装" : "Service build differs from this app: updated automatically; if that fails, reinstall to update")
            : (zh ? "服务版本与本程序不同：请重新安装以更新（以管理员启动时会自动更新）"
                  : "Service build differs from this app: reinstall to update (updated automatically when started as administrator)"),
        InputServiceHealth.NotResponding => zh
            ? "服务在运行，但输入进程没有响应；可重新安装或重启电脑"
            : "The service runs but its input worker doesn't answer; reinstall or restart Windows",
        InputServiceHealth.NotInstalled => Detail(InputServiceState.NotInstalled, zh, false),
        InputServiceHealth.Running or InputServiceHealth.Synced => Detail(InputServiceState.Running, zh, false),
        _ => Health(h, zh),
    };

    public static string Install(bool zh, bool installed) =>
        installed ? (zh ? "重新安装 / 更新（需要管理员）…" : "Reinstall / update (administrator)…")
                  : (zh ? "安装（需要管理员）…" : "Install (administrator)…");

    public static string Uninstall(bool zh) => zh ? "卸载（需要管理员）…" : "Uninstall (administrator)…";

    public static string Done(bool install, bool zh) => install
        ? (zh ? "安全桌面输入服务已安装并运行" : "Secure Desktop Input Service installed and running")
        : (zh ? "安全桌面输入服务已卸载" : "Secure Desktop Input Service removed");

    public static string Failed(bool install, bool zh) => install
        ? (zh ? "安装输入服务失败，详见日志" : "Couldn't install the input service; see the log")
        : (zh ? "卸载输入服务失败，详见日志" : "Couldn't remove the input service; see the log");
}

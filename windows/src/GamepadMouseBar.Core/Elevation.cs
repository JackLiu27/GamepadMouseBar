using System.Security;
using System.Text;

namespace GamepadMouseBar.Core;

/// <summary>What to do about one failed SendInput.</summary>
/// <param name="Suppressed">Failures swallowed (not logged) since the previous logged one.</param>
public readonly record struct SendInputFailureAction(bool Log, bool ShowElevationNotice, int Suppressed = 0);

/// <summary>
/// SendInput fails with ERROR_ACCESS_DENIED (5) when UIPI blocks a non-elevated process from
/// injecting into an elevated (Administrator / UAC) window in front. To the user it looks like a
/// frozen cursor, so a non-elevated instance shows a throttled HUD notice explaining why. The cursor
/// thread hits this up to 1000 times a second, so logging is throttled too. Not thread-safe: the
/// caller locks (cheap, and only on the failure path).
/// </summary>
public sealed class SendInputFailureThrottle
{
    public const int ErrorAccessDenied = 5;
    public const double NoticeIntervalSeconds = 45;
    public const double AccessDeniedLogIntervalSeconds = 30;
    public const double OtherLogIntervalSeconds = 2;

    double _lastNotice = double.NegativeInfinity;
    double _lastDeniedLog = double.NegativeInfinity;
    double _lastOtherLog = double.NegativeInfinity;

    int _suppressed;

    public SendInputFailureAction OnFailure(int win32Error, bool processElevated, double now)
    {
        bool denied = win32Error == ErrorAccessDenied;
        bool log;
        if (denied)
        {
            log = now - _lastDeniedLog >= AccessDeniedLogIntervalSeconds;
            if (log) _lastDeniedLog = now;
        }
        else
        {
            log = now - _lastOtherLog >= OtherLogIntervalSeconds;
            if (log) _lastOtherLog = now;
        }
        int swallowed = _suppressed;
        if (log) _suppressed = 0; else _suppressed++;

        bool notice = denied && !processElevated && now - _lastNotice >= NoticeIntervalSeconds;
        if (notice) _lastNotice = now;
        return new SendInputFailureAction(log, notice, log ? swallowed : 0);
    }
}

public static class PrivilegeText
{
    public const string ElevationNoticeZh = "当前窗口为管理员权限，请在控制台开启「以管理员权限运行」";
    public const string ElevationNoticeEn = "The window in front runs as Administrator: turn on \"Run as administrator\" in the console";

    public static string State(bool elevated, bool zh) =>
        elevated ? (zh ? "管理员权限" : "Administrator") : (zh ? "标准权限" : "Standard");

    public static string Notice(bool zh) => zh ? ElevationNoticeZh : ElevationNoticeEn;

    /// <summary>Win32 ERROR_CANCELLED: the user said No (or closed) the UAC prompt.</summary>
    public const int ErrorCancelled = 1223;

    public static string UacCancelled(bool zh) => zh ? "已取消管理员授权，设置未更改" : "Administrator prompt cancelled; nothing changed";
}

public enum StartupMode { Off, Normal, Elevated }

/// <summary>Desired state of both startup mechanisms for a mode. Exactly one (or none) is on, never both.</summary>
public readonly record struct StartupTargets(bool RunKey, bool ElevatedTask);

public static class StartupPlan
{
    public static StartupTargets For(StartupMode mode) => mode switch
    {
        StartupMode.Normal => new(RunKey: true, ElevatedTask: false),
        StartupMode.Elevated => new(RunKey: false, ElevatedTask: true),
        _ => new(false, false)
    };

    /// <summary>The effective mode from what is installed; the elevated task wins if both somehow exist.</summary>
    public static StartupMode FromInstalled(bool runKey, bool elevatedTask) =>
        elevatedTask ? StartupMode.Elevated : runKey ? StartupMode.Normal : StartupMode.Off;

    /// <summary>Console "Start with Windows" toggle.</summary>
    public static StartupMode ToggleNormal(StartupMode current) =>
        current == StartupMode.Normal ? StartupMode.Off : StartupMode.Normal;

    /// <summary>Console "Elevated startup" toggle. Turning it off falls back to normal startup.</summary>
    public static StartupMode ToggleElevated(StartupMode current) =>
        current == StartupMode.Elevated ? StartupMode.Normal : StartupMode.Elevated;

    /// <summary>Whether moving between modes touches the elevated task (that needs a UAC prompt when not elevated).</summary>
    public static bool NeedsAdmin(StartupMode from, StartupMode to) => For(from).ElevatedTask != For(to).ElevatedTask;
}

/// <summary>
/// The Task Scheduler definition for elevated startup at logon. The task is registered from this XML
/// through the Task Scheduler COM API (Schedule.Service, ITaskFolder::RegisterTask), not schtasks.exe:
/// security software (Huorong HIPS) blocks schtasks.exe launched by the app, which then exits -1 with
/// no output for /Create, /Delete and /Query alike. The XML (not bare logon-trigger defaults) is
/// needed because the defaults would stop the app after 72 hours and refuse to start it on battery.
/// </summary>
public static class ElevatedStartupTask
{
    public const string TaskName = "GamepadMouseBar Elevated Startup";

    /// <summary>Task Scheduler folder the task lives in (the root).</summary>
    public const string FolderPath = @"\";

    /// <summary>TASK_CREATE_OR_UPDATE for ITaskFolder::RegisterTask.</summary>
    public const int TaskCreateOrUpdate = 6;

    /// <summary>TASK_LOGON_INTERACTIVE_TOKEN for ITaskFolder::RegisterTask.</summary>
    public const int TaskLogonInteractiveToken = 3;

    /// <param name="userId">DOMAIN\user of the interactive user (the task only runs for them, with their desktop).</param>
    public static string Xml(string exePath, string userId)
    {
        string exe = SecurityElement.Escape(exePath) ?? "";
        string user = SecurityElement.Escape(userId) ?? "";
        // Windows paths: split on '\' explicitly (Core also runs / is tested off Windows).
        int slash = exePath.LastIndexOfAny(new[] { '\\', '/' });
        string dir = SecurityElement.Escape(slash > 0 ? exePath[..slash] : "") ?? "";
        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Starts GamepadMouseBar with administrator rights at logon, so it can control elevated windows.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{user}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{user}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{exe}</Command>
      <WorkingDirectory>{dir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";
    }
}

public enum StartupTaskOp { Create, Delete }

public readonly record struct StartupTaskRequest(StartupTaskOp Op, string? User);

/// <summary>
/// Arguments for running ourselves elevated (via UAC) just to create / delete the elevated startup
/// task through COM, then exit. The exit code is 0 on success, otherwise the failing HRESULT.
/// </summary>
public static class StartupTaskArgs
{
    public const string Flag = "--startup-task";
    public const string UserFlag = "--task-user";

    public static string[] Build(StartupTaskOp op, string? user = null)
    {
        var a = new List<string> { Flag, op == StartupTaskOp.Create ? "create" : "delete" };
        if (!string.IsNullOrEmpty(user)) { a.Add(UserFlag); a.Add(user); }
        return a.ToArray();
    }

    public static StartupTaskRequest? Parse(IReadOnlyList<string> args)
    {
        StartupTaskOp? op = null;
        string? user = null;
        for (int i = 0; i + 1 < args.Count; i++)
        {
            if (string.Equals(args[i], Flag, StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(args[i + 1], "create", StringComparison.OrdinalIgnoreCase)) op = StartupTaskOp.Create;
                else if (string.Equals(args[i + 1], "delete", StringComparison.OrdinalIgnoreCase)) op = StartupTaskOp.Delete;
            }
            else if (string.Equals(args[i], UserFlag, StringComparison.OrdinalIgnoreCase)) user = args[i + 1];
        }
        return op is StartupTaskOp o ? new StartupTaskRequest(o, user) : null;
    }
}

/// <summary>HRESULT / exit-code text for Task Scheduler failures, so the log says what went wrong.</summary>
public static class TaskSchedulerErrors
{
    public const int FileNotFound = unchecked((int)0x80070002);
    public const int PathNotFound = unchecked((int)0x80070003);
    public const int AccessDenied = unchecked((int)0x80070005);
    public const int MaxMessageLength = 300;

    /// <summary>The task (or folder) does not exist.</summary>
    public static bool IsNotFound(int hr) => hr == FileNotFound || hr == PathNotFound;

    public static string Hex(int code) => "0x" + unchecked((uint)code).ToString("X8", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Collapses whitespace / newlines and caps the length.</summary>
    public static string Trim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string one = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length <= MaxMessageLength ? one : one[..MaxMessageLength] + "…";
    }

    /// <summary>"startup task create failed: hr=0x80070005 Access is denied."</summary>
    public static string Describe(string operation, int hr, string? message)
    {
        string m = Trim(message);
        return operation + " failed: hr=" + Hex(hr) + (m.Length > 0 ? " " + m : "");
    }

    /// <summary>Exit code of the elevated helper: 0 is success, anything else (including -1) failure.</summary>
    public static bool HelperSucceeded(int exitCode) => exitCode == 0;

    /// <summary>Exit code the elevated helper reports for a failure: the HRESULT, never 0.</summary>
    public static int HelperExitCode(int hr) => hr == 0 ? 1 : hr;
}

/// <summary>
/// Windows command-line quoting (the CommandLineToArgvW / MSVC CRT rules), for ShellExecute "runas",
/// which takes one argument string instead of an argument list.
/// </summary>
public static class WinArgs
{
    public static string Join(IEnumerable<string> args) => string.Join(" ", args.Select(Quote));

    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return arg;
        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }
            sb.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        // Backslashes before the closing quote must be doubled.
        sb.Append('\\', backslashes * 2).Append('"');
        return sb.ToString();
    }

    /// <summary>Reference parser (CommandLineToArgvW rules for arguments after the program name), for tests.</summary>
    public static List<string> Split(string commandLine)
    {
        var result = new List<string>();
        var cur = new StringBuilder();
        bool inQuotes = false, any = false;
        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (c == '\\')
            {
                int n = 0;
                while (i < commandLine.Length && commandLine[i] == '\\') { n++; i++; }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    cur.Append('\\', n / 2);
                    if (n % 2 == 1) cur.Append('"');
                    else { inQuotes = !inQuotes; }
                    any = true;
                }
                else { cur.Append('\\', n); i--; any = true; }
                continue;
            }
            if (c == '"') { inQuotes = !inQuotes; any = true; continue; }
            if (!inQuotes && (c == ' ' || c == '\t'))
            {
                if (any) { result.Add(cur.ToString()); cur.Clear(); any = false; }
                continue;
            }
            cur.Append(c);
            any = true;
        }
        if (any) result.Add(cur.ToString());
        return result;
    }
}

/// <summary>Arguments for relaunching ourselves (elevated): the new instance waits for this one to exit.</summary>
public static class RelaunchArgs
{
    public const string WaitPidFlag = "--wait-pid";

    public static string[] Build(int pid) => new[] { WaitPidFlag, pid.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    public static int? ParseWaitPid(IReadOnlyList<string> args)
    {
        for (int i = 0; i + 1 < args.Count; i++)
            if (string.Equals(args[i], WaitPidFlag, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int pid) && pid > 0)
                return pid;
        return null;
    }
}

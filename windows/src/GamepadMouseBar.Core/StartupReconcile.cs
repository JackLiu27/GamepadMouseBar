namespace GamepadMouseBar.Core;

/// <summary>Whether the elevated logon task exists, as far as Task Scheduler COM could tell.</summary>
public enum TaskInstallState { NotInstalled, Installed, Unknown }

/// <summary>Everything the launch-time startup reconciliation looks at.</summary>
/// <param name="RunValue">Raw HKCU Run value, or null when absent.</param>
/// <param name="CurrentExe">Full path of the running exe.</param>
public readonly record struct StartupObserved(TaskInstallState Task, string? RunValue, string CurrentExe,
    bool ConfigStartWithWindows, bool ConfigElevatedStartup);

/// <summary>What to change. At most one of <see cref="RemoveRunValue"/> / <see cref="WriteRunValue"/>.</summary>
public readonly record struct StartupReconcilePlan(bool RemoveRunValue, bool WriteRunValue,
    bool ConfigStartWithWindows, bool ConfigElevatedStartup, bool ConfigChanged, string Reason)
{
    public bool NothingToDo => !RemoveRunValue && !WriteRunValue && !ConfigChanged;
}

/// <summary>
/// Launch-time reconciliation of the two startup mechanisms (HKCU Run value vs. the elevated logon
/// task) with config.json. Fixes the 2026-12-31 incident: both existed, the app started twice at
/// every logon and the second copy showed a blocking dialog. The installed task always wins (it is
/// what will start us at the next logon); config is corrected to match, never the other way round.
/// </summary>
public static class StartupReconciler
{
    public static StartupReconcilePlan Plan(StartupObserved o)
    {
        bool runPresent = RunValuePath.IsPresent(o.RunValue);
        bool runCurrent = runPresent && RunValuePath.PointsTo(o.RunValue, o.CurrentExe);

        if (o.Task == TaskInstallState.Installed)
        {
            // The task starts us elevated at logon: a Run value would start a second copy.
            bool changed = o.ConfigStartWithWindows || !o.ConfigElevatedStartup;
            return new(RemoveRunValue: runPresent, WriteRunValue: false,
                ConfigStartWithWindows: false, ConfigElevatedStartup: true, ConfigChanged: changed,
                Reason: "elevated task installed" + (runPresent ? "; removing Run value" : "") + (changed ? "; config -> elevated" : ""));
        }

        // No task (or unknown): config decides, as before. An elevated config without its task keeps
        // the Run value off (it never wanted one); config is left alone.
        bool wantRun = !o.ConfigElevatedStartup && o.ConfigStartWithWindows;
        bool unknown = o.Task == TaskInstallState.Unknown;
        if (wantRun)
        {
            if (runCurrent) return Keep(o, "run value up to date");
            if (runPresent) return new(false, true, o.ConfigStartWithWindows, o.ConfigElevatedStartup, false, "run value points elsewhere; rewriting");
            // Task state unknown (COM query failed): never *create* a Run value, the task may well
            // exist and that is exactly how the app ended up starting twice.
            if (unknown) return Keep(o, "task state unknown; not creating a Run value");
            return new(false, true, o.ConfigStartWithWindows, o.ConfigElevatedStartup, false, "creating run value");
        }
        if (runPresent) return new(true, false, o.ConfigStartWithWindows, o.ConfigElevatedStartup, false, "startup off in config; removing Run value");
        return Keep(o, "nothing to do");
    }

    static StartupReconcilePlan Keep(StartupObserved o, string reason) =>
        new(false, false, o.ConfigStartWithWindows, o.ConfigElevatedStartup, false, reason);
}

/// <summary>Parsing and comparing a Run value ("\"C:\path\app.exe\" args" or an unquoted path).</summary>
public static class RunValuePath
{
    public static bool IsPresent(string? value) => !string.IsNullOrWhiteSpace(value);

    /// <summary>The exe path inside a Run value, without quotes or arguments; "" when absent.</summary>
    public static string ExePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string v = value.Trim();
        if (v.StartsWith('"'))
        {
            int close = v.IndexOf('"', 1);
            return (close > 0 ? v[1..close] : v[1..]).Trim();
        }
        // Unquoted: the path ends at ".exe" when arguments follow, otherwise it is the whole value.
        int exe = v.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe >= 0 ? v[..(exe + 4)] : v;
    }

    /// <summary>Case-insensitive, slash-agnostic comparison of the Run value's exe with <paramref name="exePath"/>.</summary>
    public static bool PointsTo(string? value, string exePath)
    {
        string a = Normalize(ExePath(value));
        string b = Normalize(exePath);
        return a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The value we write: the quoted exe path.</summary>
    public static string Format(string exePath) => "\"" + exePath + "\"";

    static string Normalize(string path)
    {
        string p = path.Trim().Trim('"').Replace('/', '\\');
        while (p.Contains(@"\\", StringComparison.Ordinal) && !p.StartsWith(@"\\", StringComparison.Ordinal)) p = p.Replace(@"\\", @"\");
        return p.TrimEnd('\\');
    }
}

/// <summary>
/// A thread-safe cached value that expires after a TTL (the elevated-task COM query costs a few ms
/// and is asked from the UI thread on every console render). <see cref="Invalidate"/> after changes.
/// </summary>
public sealed class TtlCache<T>
{
    readonly object _gate = new();
    readonly Func<double> _clock;
    readonly double _ttlSeconds;
    bool _has;
    T _value = default!;
    double _at;

    public TtlCache(double ttlSeconds, Func<double> clock)
    {
        _ttlSeconds = ttlSeconds;
        _clock = clock;
    }

    /// <summary>Returns the cached value, or loads it (under the lock, so concurrent callers load once).</summary>
    public T Get(Func<T> load)
    {
        lock (_gate)
        {
            double now = _clock();
            if (_has && now - _at < _ttlSeconds && now >= _at) return _value;
            _value = load();
            _at = now;
            _has = true;
            return _value;
        }
    }

    public void Set(T value)
    {
        lock (_gate)
        {
            _value = value;
            _at = _clock();
            _has = true;
        }
    }

    public void Invalidate()
    {
        lock (_gate) _has = false;
    }
}

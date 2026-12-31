using System.Runtime.InteropServices;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Finds DualSense / DualSense Edge pads and runs one reader thread per pad, so an idle or
/// dying controller cannot hold up another one. Handles are shared, never exclusive: Steam,
/// games and Vibepollo keep haptics and adaptive triggers.
/// </summary>
internal sealed class DualSenseHidReader : IDisposable
{
    const int ScanMs = 1000;

    readonly object _gate = new();
    readonly List<Worker> _workers = new();
    readonly ManualResetEvent _stop = new(false);
    readonly object _rumbleGate = new();
    readonly RumbleCoalescer _coalescer = new();
    Thread? _scanner;

    /// <summary>Names of every open pad, whether or not it has sent input yet.</summary>
    public string ConnectedNames
    {
        get
        {
            lock (_gate)
                return string.Join(", ", _workers.Select(w => w.Session.Link?.Name).Where(n => n != null));
        }
    }

    public bool HapticsAllowed { get; set; } = true;

    static int s_lastOpenError;

    /// <summary>Last non-zero HID open error of any pad path (e.g. 1167 ERROR_DEVICE_NOT_CONNECTED when
    /// Vibepollo's virtual DualSense failed to enumerate). 0 = none seen. Any thread.</summary>
    public int LastOpenError => Volatile.Read(ref s_lastOpenError);

    /// <summary>Paths of the pads that feel UI feedback. Set by the engine each tick.</summary>
    public volatile string[] RumbleTargets = Array.Empty<string>();

    public void Start()
    {
        _scanner = new Thread(ScanLoop) { IsBackground = true, Name = "DualSenseScan" };
        _scanner.Start();
        Logger.Write("hid: passive shared reader started (non-exclusive)");
    }

    public void Poll(List<PadSnapshot> pads, List<HidTouchEvent> events)
    {
        lock (_gate)
            foreach (var w in _workers) w.Session.Poll(pads, events);
    }

    void ScanLoop()
    {
        var handles = new WaitHandle[] { _stop, _rescan };
        do
        {
            try { Scan(); }
            catch (Exception ex) { Logger.Write("hid: scan failed: " + ex.Message); }
        }
        while (WaitHandle.WaitAny(handles, ScanMs) != 0);
    }

    void Scan()
    {
        var found = EnumeratePaths();
        List<Worker> gone;
        lock (_gate)
        {
            gone = _workers.Where(w => !found.Contains(w.Path)).ToList();
            foreach (var w in gone) _workers.Remove(w);
            foreach (var path in found.Where(p => _workers.All(w => !w.Path.Equals(p, StringComparison.OrdinalIgnoreCase))))
                _workers.Add(new Worker(path));
        }
        foreach (var w in gone)
        {
            w.Stop();
            Logger.Write("hid: removed " + w.Path);
        }
    }

    static HashSet<string> EnumeratePaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Native.HidD_GetHidGuid(out Guid hidGuid);
        IntPtr set = Native.SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
        if (set == Native.InvalidHandle) return paths;
        try
        {
            var ifData = new Native.SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<Native.SP_DEVICE_INTERFACE_DATA>() };
            for (int i = 0; Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref ifData); i++)
            {
                Native.SetupDiGetDeviceInterfaceDetail(set, ref ifData, IntPtr.Zero, 0, out int needed, IntPtr.Zero);
                if (needed <= 0) continue;
                IntPtr detail = Marshal.AllocHGlobal(needed);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!Native.SetupDiGetDeviceInterfaceDetail(set, ref ifData, detail, needed, out _, IntPtr.Zero))
                        continue;
                    string? path = Marshal.PtrToStringUni(detail + 4);
                    if (string.IsNullOrEmpty(path)) continue;
                    if (path.Contains("vid_054c", StringComparison.OrdinalIgnoreCase) &&
                        (path.Contains("pid_0ce6", StringComparison.OrdinalIgnoreCase) ||
                         path.Contains("pid_0df2", StringComparison.OrdinalIgnoreCase)))
                    {
                        paths.Add(path);
                    }
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }
        return paths;
    }

    public void PulseMouseOn(params string[] pads) => Rumble(pads, false, (38, 230, 95), (65, 0, 0), (52, 255, 155));
    public void PulseGamepadMode(params string[] pads) => Rumble(pads, false, (75, 225, 215));
    public void PulseThock(params string[] pads) => Rumble(pads, false, (32, 255, 85));
    public void PulseClick(params string[] pads) => Rumble(pads, true, (24, 185, 40));
    public void PulseVoiceOn(params string[] pads) => Rumble(pads, false, (28, 220, 60));
    public void PulseVoiceOff(params string[] pads) => Rumble(pads, false, (30, 160, 50));
    public void PulseAppLaunch(params string[] pads) => Rumble(pads, false, (32, 255, 85));

    /// <summary>
    /// Latest wins (see <see cref="RumbleCoalescer"/>): a newer request on a pad makes the older
    /// pattern stop writing to it within one 5 ms slice, and stale queued patterns never start.
    /// </summary>
    void Rumble(string[] pads, bool isClick, params (int Ms, byte Right, byte Left)[] steps)
    {
        if (!HapticsAllowed || pads.Length == 0) return;
        var token = _coalescer.Begin(pads, isClick, Native.NowSeconds());
        if (token == null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            // A thread-pool exception would end the process (AppDomain.UnhandledException only logs).
            // Contain it here: the next pulse simply tries again, so haptics recover by themselves.
            try
            {
                lock (_rumbleGate)
                {
                    foreach (var step in steps)
                    {
                        var live = _coalescer.Current(token);
                        if (live.Count == 0) return;
                        SetRumble(live, step.Right, step.Left);
                        if (!SleepWhileCurrent(token, step.Ms)) break;
                    }
                    var rest = _coalescer.Current(token);
                    if (rest.Count > 0) SetRumble(rest, 0, 0);
                }
            }
            catch (Exception ex)
            {
                if (HapticsErrorLog.TryAcquire(Native.NowSeconds(), out int suppressed))
                    Logger.Write("hid: rumble failed: " + ex.GetType().Name + ": " + ex.Message + (suppressed > 0 ? $" ({suppressed} more suppressed)" : ""));
                // Best effort: never leave the motors running after a failed pattern.
                try { var rest = _coalescer.Current(token); if (rest.Count > 0) SetRumble(rest, 0, 0); } catch { }
            }
        });
    }

    static readonly RateLimiter HapticsErrorLog = RateLimiter.Synchronized(30);

    /// <summary>
    /// Health re-check (resume from sleep, stream reconnect): enumerate now instead of within 1 s, and
    /// make every parked "not a gamepad" path probe again right away.
    /// </summary>
    public void Rescan(string reason)
    {
        Worker[] workers;
        lock (_gate) workers = _workers.ToArray();
        foreach (var w in workers) w.Wake();
        _rescan.Set();
        Logger.Write("hid: rescan (" + reason + "), " + workers.Length + " path(s) known");
    }

    readonly AutoResetEvent _rescan = new(false);

    bool SleepWhileCurrent(RumbleToken token, int ms)
    {
        for (int left = ms; left > 0; left -= 5)
        {
            Thread.Sleep(Math.Min(5, left));
            if (!_coalescer.IsCurrent(token)) return false;
        }
        return true;
    }

    void SetRumble(IReadOnlyCollection<string> pads, byte right, byte left)
    {
        HidLink[] links;
        lock (_gate)
            // Never write output reports to a link that has not delivered input yet: a virtual pad that
            // is still initializing must not be disturbed.
            links = _workers.Where(w => w.Session.SawInput && pads.Contains(w.Path, StringComparer.OrdinalIgnoreCase))
                .Select(w => w.Session.Link).OfType<HidLink>().ToArray();
        foreach (var link in links)
        {
            if (link.CanWrite) WriteRumble(link, right, left);
            if (right == 0 && left == 0) WriteEnableAudioHaptics(link);
        }
    }

    /// <summary>Sends the USB audio-haptics enable report to the pad. True when at least one write landed.</summary>
    public bool EnableAudioHaptics(string padId)
    {
        HidLink[] links;
        lock (_gate)
            links = _workers.Where(w => w.Session.SawInput && string.Equals(w.Path, padId, StringComparison.OrdinalIgnoreCase))
                .Select(w => w.Session.Link).OfType<HidLink>().ToArray();
        bool ok = false;
        foreach (var link in links)
            ok |= WriteEnableAudioHaptics(link);
        return ok;
    }

    static void WriteRumble(HidLink link, byte right, byte left)
    {
        if (link.Bluetooth)
        {
            var bt = new byte[78];
            bt[0] = 0x31;
            bt[1] = 0x02;
            // Common block starts at byte 2 for this working Bluetooth framing.
            bt[2] = 0x03; // valid_flag0: rumble motors
            bt[3] = 0x40; // valid_flag1: vibration attenuation enable
            bt[4] = right;
            bt[5] = left;
            bt[2 + 36] = 0x00; // motor_power_reduction: full power
            bt[2 + 38] = 0x04; // valid_flag2: COMPATIBLE_VIBRATION2
            uint crc = BtCrc(bt, 74);
            bt[74] = (byte)(crc & 0xFF);
            bt[75] = (byte)((crc >> 8) & 0xFF);
            bt[76] = (byte)((crc >> 16) & 0xFF);
            bt[77] = (byte)((crc >> 24) & 0xFF);
            link.Write(bt);
        }
        else
        {
            var usb = new byte[63];
            usb[0] = 0x02;
            usb[1] = 0x03; // valid_flag0
            usb[2] = 0x40; // valid_flag1: vibration attenuation enable
            usb[3] = right;
            usb[4] = left;
            usb[1 + 36] = 0x00; // motor_power_reduction: full power
            usb[1 + 38] = 0x04; // valid_flag2: COMPATIBLE_VIBRATION2
            link.Write(usb);
        }
    }

    static bool WriteEnableAudioHaptics(HidLink link)
    {
        if (link.Bluetooth || !link.CanWrite) return false;
        return link.Write(DualSenseHapticsReport.EnableAudioHapticsUsb());
    }

    static uint BtCrc(byte[] report, int len)
    {
        uint crc = 0xFFFFFFFF;
        crc = CrcStep(crc, 0xA2);
        for (int i = 0; i < len; i++) crc = CrcStep(crc, report[i]);
        return crc ^ 0xFFFFFFFF;
    }

    static uint CrcStep(uint crc, byte b)
    {
        crc ^= b;
        for (int i = 0; i < 8; i++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        return crc;
    }

    public void Dispose()
    {
        _stop.Set();
        _scanner?.Join(ScanMs);
        Worker[] workers;
        lock (_gate)
        {
            workers = _workers.ToArray();
            _workers.Clear();
        }
        foreach (var w in workers) w.Stop();
    }

    sealed class Worker
    {
        readonly ManualResetEvent _stop = new(false);
        readonly AutoResetEvent _wake = new(false);
        readonly NonGamepadReprobe _reprobe = new();
        // Set by Open when the collection did not look like a gamepad. Never permanent: the path is
        // re-probed (1 s, 3 s, 10 s, then every 30 s, and at once on Rescan) — a streamed virtual
        // pad can show odd caps for a moment while it initializes.
        volatile bool _notGamepad;
        int _lastOpenError;

        public Worker(string path)
        {
            Path = path;
            Session = new HidPadSession(path, Open, Native.NowSeconds, Logger.Write,
                HidPadSession.LiveSettleSeconds, HidPadSession.LiveNeutralReopenSeconds);
            new Thread(Run) { IsBackground = true, Name = "DualSenseHID" }.Start();
        }

        public string Path { get; }
        public HidPadSession Session { get; }

        public void Stop() => _stop.Set();

        /// <summary>Skip the current wait (re-probe a parked path now).</summary>
        public void Wake() => _wake.Set();

        IHidLink? Open()
        {
            var link = HidLink.Open(Path, out bool isGamepad, out int error, out string detail);
            if (!isGamepad)
            {
                _notGamepad = true;
                _lastDetail = detail;
                return null;
            }
            if (_notGamepad || _reprobe.Misses > 0)
            {
                if (link != null) Logger.Write("hid: re-probe found a gamepad on " + Path + " after " + _reprobe.Misses + " miss(es)");
                _reprobe.OnGamepad();
            }
            _notGamepad = false;
            if (link == null && error != _lastOpenError)
                Logger.Write($"hid: open failed err={error}, retrying {Path}");
            if (link == null && error != 0) Volatile.Write(ref s_lastOpenError, error);
            _lastOpenError = error;
            return link;
        }

        string _lastDetail = "";

        void Run()
        {
            var handles = new WaitHandle[] { _stop, _wake };
            int wait = 0;
            while (WaitHandle.WaitAny(handles, wait) != 0)
            {
                try
                {
                    wait = Session.Step();
                    if (_notGamepad)
                    {
                        // Park (cheaply) instead of exiting for good, then probe again.
                        double delay = _reprobe.OnNotGamepad();
                        if (_reprobe.ShouldLogMiss)
                            Logger.Write("hid: " + Path + " is not a gamepad collection" + (_lastDetail.Length > 0 ? " (" + _lastDetail + ")" : "")
                                + ", re-probing in " + delay.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " s");
                        wait = (int)(delay * 1000);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Write("hid: reader failed: " + ex);
                    try { Session.Close(); } catch (Exception closeEx) { Logger.Write("hid: close after failure failed: " + closeEx.Message); }
                    wait = HidPadSession.MaxRetryMs;
                }
            }
            try { Session.Close(); }
            catch (Exception ex) { Logger.Write("hid: close failed: " + ex.Message); }
        }
    }
}

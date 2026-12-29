using System.Runtime.InteropServices;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Shared-mode DualSense / DualSense Edge HID reader.
/// Opens with FILE_SHARE_READ | FILE_SHARE_WRITE and never requests exclusive access,
/// so Steam, games and Vibepollo keep haptics and adaptive triggers.
/// </summary>
internal sealed class DualSenseHidReader : IDisposable
{
    readonly object _gate = new();
    readonly List<HidTouchEvent> _events = new();
    readonly List<Device> _devices = new();
    Thread? _thread;
    volatile bool _running;
    double _lastReportTime;
    string _deviceNames = "";

    public bool IsLive
    {
        get
        {
            lock (_gate)
                return _devices.Count > 0 && _lastReportTime > 0 && (Native.NowSeconds() - _lastReportTime) < 0.5;
        }
    }

    public bool HasDevices
    {
        get { lock (_gate) return _devices.Count > 0; }
    }

    public string ConnectedNames
    {
        get { lock (_gate) return _deviceNames; }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "DualSenseHID" };
        _thread.Start();
        Logger.Write("hid: passive shared reader started (non-exclusive)");
    }

    public PadSnapshot Snapshot()
    {
        lock (_gate)
        {
            var pads = _devices.Where(d => d.Latest.Connected).Select(d => d.Latest.Clone()).ToList();
            return pads.Count == 0 ? new PadSnapshot() : PadMerge.Merge(pads);
        }
    }

    public List<PadSnapshot> Snapshots()
    {
        lock (_gate)
            return _devices.Where(d => d.Latest.Connected).Select(d => d.Latest.Clone()).ToList();
    }

    public List<string> ConnectedIds()
    {
        lock (_gate) return _devices.Select(d => d.Path).ToList();
    }

    public List<HidTouchEvent> Drain(IReadOnlyCollection<string>? deviceIds = null)
    {
        lock (_gate)
        {
            if (_events.Count == 0) return new List<HidTouchEvent>();
            List<HidTouchEvent> copy;
            if (deviceIds == null)
            {
                copy = new List<HidTouchEvent>(_events);
                _events.Clear();
            }
            else
            {
                copy = _events.Where(e => deviceIds.Contains(e.DeviceId)).ToList();
                _events.RemoveAll(e => deviceIds.Contains(e.DeviceId));
            }
            return copy;
        }
    }

    void Loop()
    {
        double nextScan = 0;
        while (_running)
        {
            double now = Native.NowSeconds();
            if (now >= nextScan)
            {
                Scan();
                nextScan = now + 1.0;
            }

            bool any = false;
            Device[] snapshot;
            lock (_gate) snapshot = _devices.ToArray();
            foreach (var d in snapshot)
            {
                if (TryRead(d, out var buf, out int n) && n > 0)
                {
                    any = true;
                    HandleReport(buf.AsSpan(0, n), d);
                }
                else if (!d.LoggedReadError && IsHandleValid(d.Handle))
                {
                    d.LoggedReadError = true;
                    Logger.Write($"hid: ReadFile failed err={Marshal.GetLastWin32Error()} readLen={d.ReportLength}");
                }
            }
            if (!any) Thread.Sleep(2);
        }
    }

    void Scan()
    {
        var found = EnumeratePaths();
        lock (_gate)
        {
            var keep = new HashSet<string>(_devices.Select(d => d.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var path in found)
            {
                if (keep.Contains(path)) continue;
                var opened = TryOpen(path);
                if (opened != null)
                {
                    _devices.Add(opened);
                    Logger.Write($"hid: attached {opened.Name} pid=0x{opened.ProductId:X4} caps={opened.CapsLength} readLen={opened.ReportLength}");
                }
            }
            _devices.RemoveAll(d =>
            {
                if (found.Contains(d.Path) && IsHandleValid(d.Handle)) return false;
                CloseDevice(d);
                Logger.Write($"hid: removed {d.Name}");
                return true;
            });
            _deviceNames = string.Join(", ", _devices.Select(d => d.Name));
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

    static Device? TryOpen(string path)
    {
        // Shared read: never exclusive, never a virtual driver.
        IntPtr h = Native.CreateFile(path, Native.GENERIC_READ | Native.GENERIC_WRITE,
            Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h == Native.InvalidHandle || h == IntPtr.Zero)
        {
            h = Native.CreateFile(path, Native.GENERIC_READ,
                Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        }
        if (h == Native.InvalidHandle || h == IntPtr.Zero) return null;

        var attr = new Native.HIDD_ATTRIBUTES { Size = Marshal.SizeOf<Native.HIDD_ATTRIBUTES>() };
        if (!Native.HidD_GetAttributes(h, ref attr) ||
            attr.VendorID != DualSenseReportParser.VendorId ||
            !DualSenseReportParser.IsSupportedProduct(attr.ProductID))
        {
            Native.CloseHandle(h);
            return null;
        }

        ushort reportLen = 64;
        ushort usagePage = 0, usage = 0;
        if (Native.HidD_GetPreparsedData(h, out IntPtr prep))
        {
            if (Native.HidP_GetCaps(prep, out var caps) == 0x00110000)
            {
                reportLen = caps.InputReportByteLength;
                usagePage = caps.UsagePage;
                usage = caps.Usage;
            }
            Native.HidD_FreePreparsedData(prep);
        }

        // Gamepad / joystick collection only.
        if (usagePage != 0 && usagePage != 0x01) { Native.CloseHandle(h); return null; }
        if (usage != 0 && usage != 0x04 && usage != 0x05) { Native.CloseHandle(h); return null; }
        if (reportLen < 10) { Native.CloseHandle(h); return null; }

        // Bluetooth DualSense starts in a short 0x01 report; reading feature 0x05/0x20
        // asks it to switch to the full 0x31 report. This is a GET_FEATURE, not an output rumble.
        TryEnableFullReports(h);

        string name = attr.ProductID == DualSenseReportParser.ProductDualSenseEdge ? "DualSense Edge" : "DualSense";
        try
        {
            var buf = new byte[256];
            if (Native.HidD_GetProductString(h, buf, buf.Length))
            {
                string s = System.Text.Encoding.Unicode.GetString(buf).TrimEnd('\0');
                if (!string.IsNullOrWhiteSpace(s)) name = s;
            }
        }
        catch { /* keep default name */ }

        bool canWrite = false;
        // Re-open probe: if the handle was created with GENERIC_WRITE, output reports can be sent.
        // CreateFile above already prefers READ|WRITE shared; detect by attempting a no-op query via GetFileType is unnecessary.
        canWrite = ProbeWritable(path, h);

        Logger.Write(canWrite ? "hid: output haptics enabled" : "hid: read-only fallback");
        // JackPC working builds read at least 78 bytes. Caps often report 64 even when
        // DualSense / Vibepollo later delivers a 78-byte report; a 64-byte ReadFile then
        // fails and sticks/Options never update. Always keep the read buffer large enough.
        int readLen = Math.Min(128, Math.Max((int)reportLen, 78));
        return new Device
        {
            Path = path,
            Handle = h,
            ProductId = attr.ProductID,
            CapsLength = reportLen,
            ReportLength = readLen,
            Name = name,
            CanWrite = canWrite,
            Bluetooth = path.Contains("00001124", StringComparison.OrdinalIgnoreCase)
                || path.Contains("bthenum", StringComparison.OrdinalIgnoreCase)
        };
    }

    static bool ProbeWritable(string path, IntPtr handle)
    {
        // The open handle may be read-only if GENERIC_WRITE failed. Re-check by opening a second shared write handle.
        IntPtr probe = Native.CreateFile(path, Native.GENERIC_READ | Native.GENERIC_WRITE,
            Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (probe == Native.InvalidHandle || probe == IntPtr.Zero) return false;
        Native.CloseHandle(probe);
        _ = handle;
        return true;
    }

    public void PulseMouseOn()
    {
        if (!HapticsAllowed) return;
        ThreadPool.QueueUserWorkItem(_ => RunPattern(new (int ms, byte right, byte left)[]
        {
            (38, 230, 95), (65, 0, 0), (52, 255, 155)
        }));
    }

    public void PulseGamepadMode()
    {
        if (!HapticsAllowed) return;
        ThreadPool.QueueUserWorkItem(_ => RunPattern(new (int ms, byte right, byte left)[] { (75, 225, 215) }));
    }

    public void PulseThock()
    {
        if (!HapticsAllowed) return;
        ThreadPool.QueueUserWorkItem(_ => RunPattern(new (int ms, byte right, byte left)[] { (32, 255, 85) }));
    }

    public void PulseClick()
    {
        if (!HapticsAllowed) return;
        ThreadPool.QueueUserWorkItem(_ => RunPattern(new (int ms, byte right, byte left)[] { (24, 185, 40) }));
    }

    public void PulseStop()
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_rumbleGate) SetRumble(0, 0);
        });
    }

    public bool HapticsAllowed { get; set; } = true;

    readonly object _rumbleGate = new();

    void RunPattern((int ms, byte right, byte left)[] steps)
    {
        lock (_rumbleGate)
        {
            try
            {
                foreach (var step in steps)
                {
                    SetRumble(step.right, step.left);
                    Thread.Sleep(step.ms);
                }
            }
            finally
            {
                SetRumble(0, 0);
            }
        }
    }

    void SetRumble(byte right, byte left)
    {
        Device[] snapshot;
        lock (_gate) snapshot = _devices.ToArray();
        foreach (var d in snapshot)
        {
            if (!d.CanWrite || !IsHandleValid(d.Handle)) continue;
            try { WriteRumble(d, right, left); }
            catch { /* never break input */ }
        }
    }

    static void WriteRumble(Device d, byte right, byte left)
    {
        if (d.Bluetooth)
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
            SendOutput(d.Handle, bt);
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
            SendOutput(d.Handle, usb);
        }
    }

    static void SendOutput(IntPtr handle, byte[] report)
    {
        if (Native.HidD_SetOutputReport(handle, report, report.Length)) return;
        Native.WriteFile(handle, report, report.Length, out _, IntPtr.Zero);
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

    static void TryEnableFullReports(IntPtr handle)
    {
        try
        {
            var feat = new byte[64];
            feat[0] = 0x05;
            Native.HidD_GetFeature(handle, feat, feat.Length);
            feat[0] = 0x20;
            Native.HidD_GetFeature(handle, feat, feat.Length);
        }
        catch { /* optional */ }
    }

    static bool TryRead(Device d, out byte[] buf, out int read)
    {
        buf = d.Buffer;
        read = 0;
        if (!IsHandleValid(d.Handle)) return false;
        // Blocking ReadFile is OK on this dedicated thread; DualSense reports at 250-1000 Hz when active
        // and still streams idle reports. A disconnect unblocks with failure.
        // Read the full device buffer so a 78-byte report cannot fail a 64-byte request.
        int want = Math.Min(d.Buffer.Length, Math.Max(d.ReportLength, 78));
        if (!Native.ReadFile(d.Handle, buf, want, out read, IntPtr.Zero))
            return false;
        return read > 0;
    }

    void HandleReport(ReadOnlySpan<byte> report, Device d)
    {
        double now = Native.NowSeconds();
        if (!d.LoggedFirstReport)
        {
            d.LoggedFirstReport = true;
            int preview = Math.Min(report.Length, 16);
            var hex = Convert.ToHexString(report.Slice(0, preview));
            byte id = report.Length > 0 ? report[0] : (byte)0;
            Logger.Write($"hid: first report len={report.Length} id=0x{id:X2} bytes={hex}");
        }
        if (!DualSenseReportParser.TryParse(report, now, out var pad, out var touches))
        {
            if (!d.LoggedParseError)
            {
                d.LoggedParseError = true;
                byte id = report.Length > 0 ? report[0] : (byte)0;
                Logger.Write($"hid: parse failed len={report.Length} id=0x{id:X2}");
            }
            return;
        }
        pad.Id = d.Path;
        pad.Name = d.Name;
        pad.IsDualSense = true;
        pad.IsDualSenseEdge = d.ProductId == DualSenseReportParser.ProductDualSenseEdge;
        pad.HidLive = true;
        pad.Connected = true;
        if (report.Length > 0 && report[0] == 0x31) d.Bluetooth = true;

        lock (_gate)
        {
            d.Latest = pad;
            _lastReportTime = now;
            foreach (var t in touches)
            {
                int slot = t.Slot;
                bool changed = t.Active != d.LastActive[slot]
                    || (t.Active && t.TouchId != d.LastId[slot])
                    || (t.Active && (t.X != d.LastX[slot] || t.Y != d.LastY[slot]));
                if (!changed) continue;
                if (_events.Count >= 256) _events.RemoveRange(0, _events.Count - 255);
                _events.Add(new HidTouchEvent(t.Slot, t.Active, t.TouchId, t.X, t.Y, t.Time, d.Path));
                d.LastActive[slot] = t.Active;
                d.LastId[slot] = t.TouchId;
                if (t.Active) { d.LastX[slot] = t.X; d.LastY[slot] = t.Y; }
            }
        }
    }

    static bool IsHandleValid(IntPtr h) => h != IntPtr.Zero && h != Native.InvalidHandle;

    static void CloseDevice(Device d)
    {
        if (IsHandleValid(d.Handle)) Native.CloseHandle(d.Handle);
        d.Handle = IntPtr.Zero;
    }

    public void Dispose()
    {
        _running = false;
        lock (_gate)
        {
            foreach (var d in _devices) CloseDevice(d);
            _devices.Clear();
        }
    }

    sealed class Device
    {
        public string Path = "";
        public IntPtr Handle;
        public ushort ProductId;
        public int CapsLength;
        public int ReportLength;
        public string Name = "";
        public byte[] Buffer = new byte[128];
        public bool CanWrite;
        public bool Bluetooth;
        public bool LoggedFirstReport;
        public bool LoggedReadError;
        public bool LoggedParseError;
        public PadSnapshot Latest = new();
        public bool[] LastActive = { false, false };
        public int[] LastId = { -1, -1 };
        public double[] LastX = { double.NaN, double.NaN };
        public double[] LastY = { double.NaN, double.NaN };
    }
}

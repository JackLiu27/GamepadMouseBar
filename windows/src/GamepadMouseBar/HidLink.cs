using System.Runtime.InteropServices;
using GamepadMouseBar.Core;
using Microsoft.Win32.SafeHandles;

namespace GamepadMouseBar;

/// <summary>
/// Shared, non-exclusive handles to one DualSense HID collection. Reads are overlapped so a
/// silent pad never blocks its thread, and output reports use their own handle because
/// Windows serializes all I/O on a synchronous one.
/// </summary>
internal sealed class HidLink : IHidLink
{
    const int HidpStatusSuccess = 0x00110000;
    // Bluetooth reports are 78 bytes, USB and virtual pads use 64.
    const int BluetoothReportLength = 78;

    readonly SafeFileHandle _input;
    readonly SafeFileHandle _output;
    readonly ManualResetEvent _ready = new(false);
    readonly IntPtr _overlapped;
    readonly IntPtr _native;
    bool _pending;
    bool _disposed;

    public string Name { get; }
    public ushort ProductId { get; }
    public int InputReportLength { get; }
    public bool Bluetooth { get; }
    public bool CanWrite => !_output.IsInvalid;
    public string? Mac { get; private init; }
    public PadTransport Transport { get; private init; }
    public bool TransportConfirmed { get; private init; }
    public string DevicePath { get; private init; } = "";

    HidLink(SafeFileHandle input, SafeFileHandle output, string name, ushort productId, int reportLength, bool bluetooth)
    {
        _input = input;
        _output = output;
        Name = name;
        ProductId = productId;
        InputReportLength = reportLength;
        Bluetooth = bluetooth;
        _native = Marshal.AllocHGlobal(reportLength);
        _overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
    }

    /// <summary>Returns null when the path cannot be opened right now or is not a gamepad.</summary>
    /// <param name="detail">Why the collection was classified as not a gamepad (for the log).</param>
    public static HidLink? Open(string path, out bool isGamepad, out int error, out string detail)
    {
        isGamepad = true;
        error = 0;
        detail = "";
        var input = Open(path, Native.GENERIC_READ, Native.FILE_FLAG_OVERLAPPED);
        if (input.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            input.Dispose();
            return null;
        }

        var attr = new Native.HIDD_ATTRIBUTES { Size = Marshal.SizeOf<Native.HIDD_ATTRIBUTES>() };
        if (!Native.HidD_GetAttributes(input, ref attr) || !TryGetCaps(input, out var caps))
        {
            error = Marshal.GetLastWin32Error();
            input.Dispose();
            return null;
        }
        if (attr.VendorID != DualSenseReportParser.VendorId
            || !DualSenseReportParser.IsSupportedProduct(attr.ProductID)
            || caps.UsagePage != Native.HID_USAGE_PAGE_GENERIC
            || caps.Usage is not (Native.HID_USAGE_GENERIC_JOYSTICK or Native.HID_USAGE_GENERIC_GAMEPAD)
            || caps.InputReportByteLength < 10)
        {
            isGamepad = false;
            detail = $"vid=0x{attr.VendorID:X4} pid=0x{attr.ProductID:X4} usage={caps.UsagePage:X}/{caps.Usage:X} inLen={caps.InputReportByteLength}";
            input.Dispose();
            return null;
        }

        bool bluetooth = caps.InputReportByteLength >= BluetoothReportLength
            || path.Contains("00001124", StringComparison.OrdinalIgnoreCase)
            || path.Contains("bthenum", StringComparison.OrdinalIgnoreCase);
        if (bluetooth) RequestFullReports(input, caps.FeatureReportByteLength);

        var output = Open(path, Native.GENERIC_READ | Native.GENERIC_WRITE, 0);
        string name = ProductName(input, attr.ProductID);
        string manufacturer = HidString(input, Native.HidD_GetManufacturerString);
        var cls = TransportClassifier.Classify(path, name, manufacturer);
        if (bluetooth && cls.Transport != PadTransport.StreamVirtual) cls = (PadTransport.Bluetooth, true);
        // Identity: the Bluetooth HID serial is the MAC; on USB / DS5Dongle read feature report 0x09
        // (pairing info) once, on the shared handle. Never on Bluetooth (it can change the report mode).
        string? mac = PadIdentity.NormalizeMac(HidString(input, Native.HidD_GetSerialNumberString));
        if (mac == null && cls.Transport.IsWiredClass()) mac = ReadPairingMac(input, caps.FeatureReportByteLength);
        return new HidLink(input, output, name, attr.ProductID, caps.InputReportByteLength, bluetooth)
        {
            Mac = mac,
            Transport = cls.Transport,
            TransportConfirmed = cls.Confirmed,
            DevicePath = path,
        };
    }

    static string? ReadPairingMac(SafeFileHandle handle, int featureLength)
    {
        var feature = new byte[Math.Max(featureLength, 64)];
        feature[0] = 0x09;
        return Native.HidD_GetFeature(handle, feature, feature.Length) ? PadIdentity.MacFromPairingReport(feature) : null;
    }

    delegate bool HidStringGetter(SafeFileHandle handle, byte[] buffer, int length);

    static string HidString(SafeFileHandle handle, HidStringGetter getter)
    {
        var buf = new byte[256];
        try
        {
            if (!getter(handle, buf, buf.Length)) return "";
            string s = System.Text.Encoding.Unicode.GetString(buf);
            int end = s.IndexOf('\0');
            return (end >= 0 ? s[..end] : s).Trim();
        }
        catch { return ""; }
    }

    public HidReadResult Read(byte[] buffer, int timeoutMs, out int count, out int error)
    {
        count = 0;
        error = 0;
        if (!_pending)
        {
            _ready.Reset();
            Marshal.StructureToPtr(new NativeOverlapped { EventHandle = _ready.SafeWaitHandle.DangerousGetHandle() }, _overlapped, false);
            if (!Native.ReadFile(_input, _native, InputReportLength, IntPtr.Zero, _overlapped))
            {
                error = Marshal.GetLastWin32Error();
                if (error != Native.ERROR_IO_PENDING) return HidReadResult.Failed;
                error = 0;
            }
            _pending = true;
        }
        if (!_ready.WaitOne(timeoutMs)) return HidReadResult.Timeout;

        _pending = false;
        if (!Native.GetOverlappedResult(_input, _overlapped, out count, false))
        {
            error = Marshal.GetLastWin32Error();
            return HidReadResult.Failed;
        }
        if (count <= 0) return HidReadResult.Timeout;
        Marshal.Copy(_native, buffer, 0, count);
        return HidReadResult.Report;
    }

    /// <summary>True when the report was delivered (SetOutputReport, else WriteFile).</summary>
    public bool Write(byte[] report)
    {
        try
        {
            return Native.HidD_SetOutputReport(_output, report, report.Length)
                || Native.WriteFile(_output, report, report.Length, out _, IntPtr.Zero);
        }
        catch (ObjectDisposedException) { return false; /* the pad was unplugged mid-rumble */ }
        // Any other failure (handle closed under us, driver error surfaced as an exception) is a
        // failed write, never a dead haptics thread or process.
        catch (Exception) { return false; }
    }

    /// <summary>Must run on the reading thread, which owns the pending read.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_pending)
        {
            // The driver still owns the buffer until the canceled read completes.
            Native.CancelIoEx(_input, _overlapped);
            Native.GetOverlappedResult(_input, _overlapped, out _, true);
        }
        _input.Dispose();
        _output.Dispose();
        _ready.Dispose();
        Marshal.FreeHGlobal(_overlapped);
        Marshal.FreeHGlobal(_native);
    }

    static SafeFileHandle Open(string path, uint access, uint flags) =>
        Native.CreateFile(path, access, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
            IntPtr.Zero, Native.OPEN_EXISTING, flags, IntPtr.Zero);

    static bool TryGetCaps(SafeFileHandle handle, out Native.HIDP_CAPS caps)
    {
        caps = default;
        if (!Native.HidD_GetPreparsedData(handle, out IntPtr prep)) return false;
        try { return Native.HidP_GetCaps(prep, out caps) == HidpStatusSuccess; }
        finally { Native.HidD_FreePreparsedData(prep); }
    }

    /// <summary>
    /// A Bluetooth DualSense sends a short 0x01 report until these feature reports are read,
    /// then switches to the full 0x31 report. USB and virtual pads are always full.
    /// </summary>
    static void RequestFullReports(SafeFileHandle handle, int featureLength)
    {
        foreach (byte id in new byte[] { 0x05, 0x20 })
        {
            var feature = new byte[Math.Max(featureLength, 64)];
            feature[0] = id;
            Native.HidD_GetFeature(handle, feature, feature.Length);
        }
    }

    static string ProductName(SafeFileHandle handle, ushort productId)
    {
        var buf = new byte[256];
        if (Native.HidD_GetProductString(handle, buf, buf.Length))
        {
            string s = System.Text.Encoding.Unicode.GetString(buf);
            int end = s.IndexOf('\0');
            if (end >= 0) s = s[..end];
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        return productId == DualSenseReportParser.ProductDualSenseEdge ? "DualSense Edge" : "DualSense";
    }
}

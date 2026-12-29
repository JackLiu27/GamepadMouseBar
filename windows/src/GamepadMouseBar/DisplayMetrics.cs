using System.Runtime.InteropServices;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Monitor facts for cursor speed. The physical width comes from the monitor's current display
/// mode (EnumDisplaySettings), which is in real pixels whatever DPI awareness the process ended up
/// with, so 4K @ 175 % is always 3840 wide. Speed = width / 1920 (DisplayScale).
/// </summary>
internal static class DisplayMetrics
{
    const int MDT_EFFECTIVE_DPI = 0;
    const int ENUM_CURRENT_SETTINGS = -1;

    [DllImport("shcore.dll")]
    static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    static extern uint GetDpiForSystem();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll")] static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] static extern int GetAwarenessFromDpiAwarenessContext(IntPtr value);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public Native.RECT rcMonitor;
        public Native.RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    const double RefreshSeconds = 0.25;
    static IntPtr _monitor;
    static double _refreshAt;
    static (double Dpi, int Width, int Height, int Hz) _metrics = (96, 1920, 1080, 60);
    static string _logged = "";

    /// <summary>Forget the cached monitor (display topology changed). Cursor thread.</summary>
    public static void Invalidate()
    {
        _monitor = IntPtr.Zero;
        _refreshAt = 0;
        _logged = "";
    }

    /// <summary>0 unaware, 1 system aware, 2 per-monitor aware (V1 or V2).</summary>
    public static int ThreadDpiAwareness()
    {
        try { return GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext()); }
        catch { return -1; }
    }

    /// <summary>Called on every cursor tick; monitor details are only queried again on a monitor change or a timeout.</summary>
    public static double ScaleForPoint(Point physical, double userMultiplier, double now)
    {
        var pt = new Native.POINT { X = physical.X, Y = physical.Y };
        IntPtr mon = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
        if (mon != _monitor || now >= _refreshAt)
        {
            _metrics = Query(mon);
            _monitor = mon;
            _refreshAt = now + RefreshSeconds;
            string line = $"display: {_metrics.Width}x{_metrics.Height} physical @ {_metrics.Hz} Hz, dpi={_metrics.Dpi} ({_metrics.Dpi / 96.0:P0}), " +
                          $"awareness={ThreadDpiAwareness()}, speed scale={DisplayScale.Compute(_metrics.Dpi, _metrics.Width, _metrics.Height):0.###} " +
                          $"({DisplayScale.BaselineWidthsPerSecond:0.####} widths/s, same as the Mac baseline)";
            if (line != _logged) { _logged = line; Logger.Write(line); }
        }
        return DisplayScale.Compute(_metrics.Dpi, _metrics.Width, _metrics.Height, userMultiplier);
    }

    static (double Dpi, int Width, int Height, int Hz) Query(IntPtr mon)
    {
        int width = 1920, height = 1080, hz = 60;
        var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>(), szDevice = "" };
        if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi))
        {
            width = Math.Max(1, mi.rcMonitor.Right - mi.rcMonitor.Left);
            height = Math.Max(1, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>(), dmDeviceName = "", dmFormName = "" };
            if (!string.IsNullOrEmpty(mi.szDevice) && EnumDisplaySettings(mi.szDevice, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmPelsWidth > 0)
            {
                // Real pixels, even if this process were DPI-virtualized.
                width = (int)dm.dmPelsWidth;
                height = (int)dm.dmPelsHeight;
                if (dm.dmDisplayFrequency > 1) hz = (int)dm.dmDisplayFrequency;
            }
        }

        double dpi = 96;
        try
        {
            if (mon != IntPtr.Zero && GetDpiForMonitor(mon, MDT_EFFECTIVE_DPI, out uint dx, out _) == 0 && dx > 0)
                dpi = dx;
            else
            {
                uint sys = GetDpiForSystem();
                if (sys > 0) dpi = sys;
            }
        }
        catch
        {
            dpi = 96;
        }

        return (dpi, width, height, hz);
    }
}

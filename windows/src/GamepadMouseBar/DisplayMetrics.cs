using System.Runtime.InteropServices;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal static class DisplayMetrics
{
    const int MDT_EFFECTIVE_DPI = 0;

    [DllImport("shcore.dll")]
    static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    static extern uint GetDpiForSystem();

    public static double ScaleForPoint(Point physical, double userMultiplier)
    {
        var pt = new Native.POINT { X = physical.X, Y = physical.Y };
        IntPtr mon = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
        var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        int width = 1920, height = 1080;
        if (mon != IntPtr.Zero && Native.GetMonitorInfo(mon, ref mi))
        {
            width = Math.Max(1, mi.rcMonitor.Width);
            height = Math.Max(1, mi.rcMonitor.Height);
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

        return DisplayScale.Compute(dpi, width, height, userMultiplier);
    }
}

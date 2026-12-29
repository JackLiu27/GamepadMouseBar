namespace GamepadMouseBar.Core;

/// <summary>
/// Converts the macOS cursor baseline into Windows physical pixels.
/// Baseline: Jack's Mac mini drives a 4K TV as "looks like 1920 x 1080" and moves 1850 pt/s at 1.0x,
/// i.e. 1850 / 1920 = 0.9635 screen widths per second. Windows matches that screen-width fraction
/// on every display: scale = physical width / 1920. DPI scaling (125 %, 175 %, 200 %) does not change
/// speed; it only changes how big things are drawn. (The old max(DPI, resolution) rule made
/// 1080p @ 125 % 25 % faster, and a process that saw DPI-virtualized coordinates 12.5 % slower.)
/// </summary>
public static class DisplayScale
{
    public const double BaselineDpi = 96.0;
    public const double BaselineWidth = 1920.0;
    public const double BaselineHeight = 1080.0;
    /// <summary>Screen widths per second at full tilt and 1.0x on the Mac baseline.</summary>
    public const double BaselineWidthsPerSecond = StickMath.MaxCursorSpeed / BaselineWidth;

    /// <param name="dpi">Kept for logging / callers; it does not affect speed.</param>
    /// <param name="pixelWidth">Physical pixel width of the monitor under the cursor.</param>
    public static double Compute(double dpi, int pixelWidth, int pixelHeight, double userMultiplier = 1.0)
    {
        _ = dpi; _ = pixelHeight;
        double widthScale = pixelWidth > 0 ? pixelWidth / BaselineWidth : 1.0;
        double mul = userMultiplier <= 0 ? 1.0 : userMultiplier;
        return Math.Clamp(widthScale * mul, 0.25, 8.0);
    }

    /// <summary>Seconds to cross the full monitor width at full tilt (parity tests).</summary>
    public static double TraversalSeconds(int pixelWidth, double dpi, double userMultiplier = 1.0) =>
        pixelWidth / (StickMath.MaxCursorSpeed * Compute(dpi, pixelWidth, 0, userMultiplier));
}

/// <summary>
/// Absolute virtual-desktop coordinates for SendInput (MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK).
/// Windows maps a normalized value N to pixel floor(N * size / 65536); aiming at the pixel centre
/// makes every pixel land exactly, with no one-pixel drift at the far edge.
/// </summary>
public static class AbsoluteMapping
{
    public static int ToNormalized(int pixel, int origin, int size)
    {
        size = Math.Max(1, size);
        long offset = Math.Clamp((long)pixel - origin, 0, size - 1);
        return (int)Math.Min(65535, (offset * 65536 + 32768) / size);
    }

    public static int ToPixel(int normalized, int origin, int size) =>
        origin + (int)((long)normalized * Math.Max(1, size) / 65536);
}

/// <summary>
/// Measures how often a pad really reports (time between HID reports). Local USB / DS5Dongle /
/// Bluetooth pads report every 1-4 ms; a pad streamed over the LAN (Nightjar -> Vibepollo) arrives
/// in bursts with gaps of 8-20 ms. Gaps longer than <see cref="IdleGap"/> are a pad at rest (virtual
/// pads only report on change) and are not counted.
/// </summary>
public sealed class ReportIntervalTracker
{
    public const double IdleGap = 0.050;
    const double Alpha = 0.1;
    double _last = -1;

    public double Interval { get; private set; }

    public void Observe(double reportTime)
    {
        if (reportTime <= 0 || reportTime == _last) return;
        if (_last > 0)
        {
            double gap = reportTime - _last;
            if (gap > 0 && gap <= IdleGap)
                Interval = Interval <= 0 ? gap : Interval + (gap - Interval) * Alpha;
        }
        _last = reportTime;
    }
}

/// <summary>
/// When the engine's virtual cursor must be re-read from GetCursorPos. Besides the existing rules
/// (no virtual cursor yet, the user moved the real mouse, or it drifted far), a display / session
/// change (Vibepollo tears the virtual 4K display down and re-creates it on stream exit / re-entry)
/// or a controller (re)attaching always resyncs, so absolute positioning never uses a stale desktop.
/// </summary>
public static class CursorSync
{
    public const double IdleTolerancePx = 1.5;
    public const double MovingTolerancePx = 60;

    public static bool ShouldResync(bool hasVirtual, double distanceToSystem, bool idle, bool environmentChanged) =>
        !hasVirtual || environmentChanged
        || (idle && distanceToSystem > IdleTolerancePx)
        || distanceToSystem > MovingTolerancePx;
}

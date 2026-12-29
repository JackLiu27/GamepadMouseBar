namespace GamepadMouseBar.Core;

/// <summary>
/// Converts macOS logical-point speeds into Windows physical pixels.
/// macOS 1.0x is 1850 points/s. A 4K TV at 2x is ~1920x1080 points, so Windows
/// 1.0x on 4K / high-DPI must travel the same fraction of the screen per second.
/// Windows SendInput / GetCursorPos use physical pixels when the process is Per-Monitor DPI aware.
/// </summary>
public static class DisplayScale
{
    public const double BaselineDpi = 96.0;
    public const double BaselineWidth = 1920.0;
    public const double BaselineHeight = 1080.0;

    public static double Compute(double dpi, int pixelWidth, int pixelHeight, double userMultiplier = 1.0)
    {
        double dpiScale = dpi > 0 ? dpi / BaselineDpi : 1.0;
        double widthScale = pixelWidth > 0 ? pixelWidth / BaselineWidth : 1.0;
        double heightScale = pixelHeight > 0 ? pixelHeight / BaselineHeight : 1.0;
        double resolutionScale = Math.Max(widthScale, heightScale);
        // Take the larger of DPI scale and 1080p-relative resolution so:
        // 1080p @ 125% -> 1.25, 4K @ 100% -> 2.0, 4K @ 200% -> 2.0 (not 4.0).
        double scale = Math.Max(dpiScale, resolutionScale);
        double mul = userMultiplier <= 0 ? 1.0 : userMultiplier;
        return Math.Clamp(scale * mul, 0.5, 6.0);
    }
}

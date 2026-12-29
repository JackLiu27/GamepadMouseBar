namespace GamepadMouseBar.Core;

public enum TouchpadSensitivityPreset
{
    Fine,
    Standard,
    Fast
}

public static class TouchpadMath
{
    public const double HalfWidthMm = 26.0;
    public const double HalfHeightMm = 11.5;
    public const double AspectY = 23.0 / 52.0;
    public const double TouchdownDeadzoneMm = 0.75;

    public static double Scale(TouchpadSensitivityPreset preset) => preset switch
    {
        TouchpadSensitivityPreset.Standard => 1.3,
        TouchpadSensitivityPreset.Fast => 1.65,
        _ => 1.0
    };

    public static string MenuTitle(TouchpadSensitivityPreset preset) => preset switch
    {
        TouchpadSensitivityPreset.Standard => "Standard",
        TouchpadSensitivityPreset.Fast => "Fast",
        _ => "Fine (Mac feel)"
    };

    public static TouchpadSensitivityPreset ParsePreset(string? raw)
    {
        if (string.Equals(raw, "standard", StringComparison.OrdinalIgnoreCase)) return TouchpadSensitivityPreset.Standard;
        if (string.Equals(raw, "fast", StringComparison.OrdinalIgnoreCase)) return TouchpadSensitivityPreset.Fast;
        return TouchpadSensitivityPreset.Fine;
    }

    public static string PresetId(TouchpadSensitivityPreset preset) => preset switch
    {
        TouchpadSensitivityPreset.Standard => "standard",
        TouchpadSensitivityPreset.Fast => "fast",
        _ => "fine"
    };

    public static double Smoothstep(double edge0, double edge1, double x)
    {
        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    /// <summary>
    /// MacBook-style pointer gain (px per physical mm), matching macOS v1.2.0.
    /// Slow 7.2→9.8, glide 9.8→24.0, flick 24.0→46.0.
    /// </summary>
    public static double GainPxPerMm(double speedMmPerSec)
    {
        double slowZone = 7.2 + 2.6 * Smoothstep(0.0, 18.0, speedMmPerSec);
        double glideZone = 14.2 * Smoothstep(18.0, 75.0, speedMmPerSec);
        double flickZone = 22.0 * Smoothstep(75.0, 200.0, speedMmPerSec);
        return slowZone + glideZone + flickZone;
    }

    /// <summary>HID 12-bit coords → GameController-style -1...+1 ( +Y is top ).</summary>
    public static (double Nx, double Ny) NormalizeTouch(int rx, int ry)
    {
        double nx = rx / 1919.0 * 2.0 - 1.0;
        double ny = 1.0 - ry / 1079.0 * 2.0;
        return (nx, ny);
    }
}

using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

public class StickMathTests
{
    [Fact]
    public void ClampDt_MatchesMacRange()
    {
        Assert.Equal(0.001, StickMath.ClampDt(0));
        Assert.Equal(0.05, StickMath.ClampDt(1));
        Assert.Equal(0.01, StickMath.ClampDt(0.01));
    }

    [Fact]
    public void LeftDeadzone_IsCircularNinePercent()
    {
        var (ux, uy, f) = StickMath.Radial(0.05, 0.05, StickMath.LeftDeadzone, StickMath.LeftCurve);
        Assert.Equal(0, f);
        Assert.Equal(0, ux);
        Assert.Equal(0, uy);
    }

    [Fact]
    public void LeftCurve_IsPrecisionPower()
    {
        Assert.Equal(Math.Pow(0.5, 2.1), StickMath.LeftCurve(0.5), 9);
        Assert.Equal(1.0, StickMath.LeftCurve(1.0), 9);
        Assert.True(StickMath.LeftCurve(0.4) < StickMath.LeftCurve(0.7));
    }

    [Fact]
    public void CruiseBoost_RampsAfterHoldAndDecaysWhenReleased()
    {
        var boost = new CruiseBoost();
        Assert.Equal(1.0, boost.Update(0.90, 1, 0, 0.01, 0.00), 5);
        Assert.Equal(1.0, boost.Update(0.90, 1, 0, 0.01, 0.10), 5);
        double mid = boost.Update(0.90, 1, 0, 0.01, 0.12 + 0.175);
        Assert.InRange(mid, 1.2, 2.2);
        double full = boost.Update(0.90, 1, 0, 0.01, 0.12 + 0.350);
        Assert.Equal(1.6, full, 5);
        double decayed = boost.Update(0.50, 1, 0, 0.080, 0.60);
        Assert.Equal(1.0, decayed, 5);
    }

    [Fact]
    public void CruiseBoost_ResetsOnSharpDirectionReverse()
    {
        var boost = new CruiseBoost();
        boost.Update(0.95, 1, 0, 0.01, 0.0);
        boost.Update(0.95, 1, 0, 0.01, 0.50);
        Assert.True(boost.Multiplier > 1.2);
        boost.Update(0.95, -1, 0, 0.01, 0.51);
        Assert.Equal(1.0, boost.Multiplier, 5);
    }

    [Fact]
    public void SmoothStick_MovesTowardRawWithoutJumpingPastIt()
    {
        double next = StickMath.SmoothStick(0, 1, 0.012);
        Assert.InRange(next, 0.5, 0.7);
    }

    [Fact]
    public void StickMath_NeverProducesNaN_ForZeroDtZeroMagFullDeflectionOrReverse()
    {
        Assert.Equal(StickMath.MinDt, StickMath.ClampDt(0));
        Assert.Equal(StickMath.MinDt, StickMath.ClampDt(double.NaN));
        Assert.True(StickMath.IsFinite(StickMath.SmoothStick(double.NaN, 0.4, 0)));
        Assert.True(StickMath.IsFinite(StickMath.SmoothStick(0.2, double.PositiveInfinity, 0.004)));

        var (zx, zy, zf) = StickMath.Radial(0, 0, StickMath.LeftDeadzone, StickMath.LeftCurve);
        Assert.Equal(0, zf);
        Assert.True(StickMath.IsFinite(zx) && StickMath.IsFinite(zy));

        var (fx, fy) = StickMath.LeftStickVelocity(1, 0);
        Assert.True(StickMath.IsFinite(fx) && StickMath.IsFinite(fy));
        Assert.InRange(fx, 0.99, 1.01);

        var boost = new CruiseBoost();
        double a = boost.Update(1.0, 1, 0, 0, 1.0);
        double b = boost.Update(1.0, -1, 0, 0.004, 1.2);
        Assert.True(StickMath.IsFinite(a) && StickMath.IsFinite(b));
        Assert.Equal(1.0, b, 5);
    }

    [Fact]
    public void MouseGuard_ClearsAfterKeyboardCloseWhenClocksMatch()
    {
        Assert.True(StickMath.MouseGuardActive(true, anyButton: true, now: 10.00, until: 10.15));
        Assert.True(StickMath.MouseGuardActive(true, anyButton: false, now: 10.10, until: 10.15));
        Assert.False(StickMath.MouseGuardActive(true, anyButton: false, now: 10.16, until: 10.15));
        Assert.False(StickMath.MouseGuardActive(true, anyButton: false, now: 50.0, until: 10.15));
    }

    [Fact]
    public void RightCurve_IsQuadratic()
    {
        Assert.Equal(0.25, StickMath.RightCurve(0.5), 9);
    }

    [Fact]
    public void FullDeflection_StaysInsideUnitCircle()
    {
        var (vx, vy) = StickMath.LeftStickVelocity(1, 0);
        Assert.InRange(vx, 0.99, 1.01);
        Assert.Equal(0, vy, 5);
    }
}

public class TouchpadMathTests
{
    [Fact]
    public void SensitivityPresets_MatchMac()
    {
        Assert.Equal(1.0, TouchpadMath.Scale(TouchpadSensitivityPreset.Fine));
        Assert.Equal(1.3, TouchpadMath.Scale(TouchpadSensitivityPreset.Standard));
        Assert.Equal(1.65, TouchpadMath.Scale(TouchpadSensitivityPreset.Fast));
    }

    [Fact]
    public void Gain_SlowAndFastEnds()
    {
        Assert.Equal(7.2, TouchpadMath.GainPxPerMm(0), 5);
        Assert.True(TouchpadMath.GainPxPerMm(200) > 40);
        Assert.True(TouchpadMath.GainPxPerMm(40) > TouchpadMath.GainPxPerMm(10));
    }
}

public class DualSenseParserTests
{
    [Fact]
    public void UsbReport_ParsesButtonsTouchAndEdgePaddles()
    {
        var r = new byte[64];
        r[0] = 0x01;
        r[1] = 128; r[2] = 128; r[3] = 128; r[4] = 128;
        r[8] = 0x28; // hat released (8) + Cross (0x20)
        r[9] = 0x10; // Create
        r[10] = 0xC0; // left + right paddles
        // touch slot 0 at offset 33
        r[33] = 0x05; // active, id 5
        r[34] = 0x00; r[35] = 0x00; r[36] = 0x00;

        Assert.True(DualSenseReportParser.TryParse(r, 1.0, out var pad, out var touches));
        Assert.True(pad.Cross);
        Assert.True(pad.Create);
        Assert.True(pad.LeftPaddle);
        Assert.True(pad.RightPaddle);
        Assert.False(pad.FnL);
        Assert.True(pad.Touch0.Active);
        Assert.Equal(5, pad.Touch0.TouchId);
        Assert.Equal(2, touches.Length);
    }

    [Fact]
    public void BluetoothReport_UsesShiftedOffsets()
    {
        var r = new byte[78];
        r[0] = 0x31;
        r[1] = 0x01;
        r[2] = 128; r[3] = 128; r[4] = 128; r[5] = 128;
        r[9] = 0x08; // hat released
        r[10] = 0x20; // Options
        r[11] = 0x10; // FnL
        r[34] = 0x80; // finger up
        r[38] = 0x80;

        Assert.True(DualSenseReportParser.TryParse(r, 1.0, out var pad, out _));
        Assert.True(pad.Options);
        Assert.True(pad.FnL);
        Assert.False(pad.Touch0.Active);
    }

    [Fact]
    public void ShortBluetoothReport_HasNoTouch()
    {
        var r = new byte[10];
        r[0] = 0x01;
        r[1] = 200; r[2] = 20; r[3] = 128; r[4] = 128;
        r[5] = 0x08 | 0x10; // hat released + square
        r[8] = 0; r[9] = 0;
        Assert.True(DualSenseReportParser.TryParse(r, 0, out var pad, out var touches));
        Assert.True(pad.Square);
        Assert.True(pad.LeftX > 0.4);
        Assert.True(pad.LeftY > 0.4);
        Assert.Empty(touches);
    }
}

public class ConfigTests
{
    [Fact]
    public void DefaultEdgeBindings_MatchUserRequest()
    {
        var cfg = new AppConfig();
        cfg.Normalize();
        Assert.Equal(PadActions.VoiceTyping, cfg.EdgeLeftPaddle);
        Assert.Equal(PadActions.ToggleMode, cfg.EdgeRightPaddle);
        Assert.Equal(PadActions.ToggleKeyboard, cfg.EdgeFnL);
        Assert.Equal(PadActions.TogglePause, cfg.EdgeFnR);
        Assert.Equal(PadActions.None, cfg.L3);
        Assert.Equal(PadActions.None, cfg.R3);
        Assert.Equal(1.0, cfg.CursorSpeedMultiplier);
        Assert.Equal(1.6, cfg.CursorEdgeBoost);
        Assert.Equal(2000, cfg.OptionsLongPressMs);
        Assert.True(cfg.Haptics);
        Assert.Equal("mic_or_create_long", cfg.VoiceTypingTrigger);
        Assert.True(cfg.VoiceMicEnabled);
        Assert.Equal(2000, cfg.CreateLongPressMs);
        foreach (var name in AppConfig.DefaultIgnoreProcesses)
            Assert.Contains(cfg.IgnoreProcesses, x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(cfg.FnShortcuts);
    }

    [Fact]
    public void FnShortcuts_KeepKnownSlotsAndDropEmptyPaths()
    {
        var cfg = new AppConfig
        {
            FnShortcuts = new Dictionary<string, string>
            {
                ["up"] = @"C:\Apps\Nightjar.exe",
                ["LEFT"] = @"C:\Apps\Chrome.lnk",
                ["down"] = "  ",
                ["triangle"] = @"C:\Apps\Nope.exe"
            }
        };
        cfg.Normalize();
        Assert.Equal(@"C:\Apps\Nightjar.exe", cfg.FnShortcuts["up"]);
        Assert.Equal(@"C:\Apps\Chrome.lnk", cfg.FnShortcuts["left"]);
        Assert.False(cfg.FnShortcuts.ContainsKey("down"));
        Assert.False(cfg.FnShortcuts.ContainsKey("triangle"));
        Assert.Equal("Nightjar", FnShortcuts.DisplayName(@"C:\Apps\Nightjar.exe"));
        Assert.Equal("Not Set", FnShortcuts.DisplayName(null));
        Assert.Equal("Fn + ←", FnShortcuts.MenuLabel("left"));
        Assert.Equal(4, FnShortcuts.Slots.Length);
    }
}

public class DisplayScaleTests
{
    [Fact]
    public void FullHd_100Percent_IsUnity()
    {
        Assert.Equal(1.0, DisplayScale.Compute(96, 1920, 1080), 5);
    }

    [Fact]
    public void FourK_100Percent_UsesResolutionScale()
    {
        Assert.Equal(2.0, DisplayScale.Compute(96, 3840, 2160), 5);
    }

    [Fact]
    public void FourK_200Percent_DoesNotDoubleApply()
    {
        Assert.Equal(2.0, DisplayScale.Compute(192, 3840, 2160), 5);
    }

    [Fact]
    public void FullHd_125Percent_UsesDpiScale()
    {
        Assert.Equal(1.25, DisplayScale.Compute(120, 1920, 1080), 5);
    }

    [Fact]
    public void UserMultiplier_AppliesAfterDisplayScale()
    {
        Assert.Equal(3.0, DisplayScale.Compute(96, 3840, 2160, 1.5), 5);
    }
}

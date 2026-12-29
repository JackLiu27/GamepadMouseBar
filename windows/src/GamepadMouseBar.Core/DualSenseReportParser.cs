namespace GamepadMouseBar.Core;

/// <summary>
/// Passive DualSense / DualSense Edge HID report parser.
/// USB report 0x01 payload offset 32 for touch; BT report 0x31 payload offset 33.
/// Edge extras live in buttons[2] upper nibble: USB byte 10 / BT byte 11 when the report ID is present.
/// </summary>
public static class DualSenseReportParser
{
    public const ushort VendorId = 0x054C;
    public const ushort ProductDualSense = 0x0CE6;
    public const ushort ProductDualSenseEdge = 0x0DF2;

    public static bool IsSupportedProduct(ushort pid) =>
        pid == ProductDualSense || pid == ProductDualSenseEdge;

    public static bool TryParse(ReadOnlySpan<byte> report, double time, out PadSnapshot pad, out HidTouchEvent[] touches)
    {
        pad = new PadSnapshot();
        touches = Array.Empty<HidTouchEvent>();
        if (report.Length < 1) return false;

        byte id = report[0];
        int baseOff;
        int payloadOff;
        bool hasTouch;

        if (id == 0x01)
        {
            // USB full reports are 64 bytes. Bluetooth can also send report ID 0x01
            // in a 10-byte or 78-byte minimal layout where buttons/triggers are swapped
            // and the touchpad is absent. Vibepollo/VHF logs often show reportLen=78.
            if (report.Length >= 78 && IsBluetoothMinimal01(report))
                return ParseBluetoothMinimal78(report, out pad, out touches);
            baseOff = 1;
            if (report.Length >= 64)
            {
                payloadOff = 32;
                hasTouch = true;
            }
            else if (report.Length >= 10)
            {
                return ParseShortBluetooth(report, out pad, out touches);
            }
            else return false;
        }
        else if (id == 0x31)
        {
            if (report.Length < 42) return false;
            baseOff = 2;          // report ID + BT header
            payloadOff = 33;      // user-specified BT touch offset
            hasTouch = report.Length >= baseOff + 41;
        }
        else if (report.Length >= 63 && report[0] != 0x01 && report[0] != 0x31)
        {
            // Some stacks strip the report ID; treat as USB payload.
            return TryParseUsbPayload(report, time, out pad, out touches);
        }
        else return false;

        return Fill(report, baseOff, payloadOff, hasTouch, time, id == 0x31, out pad, out touches);
    }

    /// <summary>
    /// Bluetooth DualSense may present report ID 0x01 in a 78-byte buffer before
    /// enhanced 0x31 reports start. USB full reports keep triggers at bytes 5-6 and
    /// the hat/buttons at byte 8; the minimal BT layout swaps those fields.
    /// </summary>
    public static bool IsBluetoothMinimal01(ReadOnlySpan<byte> report)
    {
        if (report.Length < 10 || report[0] != 0x01) return false;
        if (report.Length < 64) return true;
        // USB/VHF full reports mark idle touch contacts with bit7 set at byte 33/37.
        if (report.Length >= 38 && ((report[33] & 0x80) != 0 || (report[37] & 0x80) != 0))
            return false;
        int hatMinimal = report[5] & 0x0F;
        int hatUsb = report.Length > 8 ? report[8] & 0x0F : 0xFF;
        bool minimalHat = hatMinimal <= 8;
        bool usbHat = hatUsb <= 8;
        // Minimal: hat lives in byte 5. USB full: hat lives in byte 8 and byte 5 is L2.
        if (minimalHat && report[5] >= 0x08 && !usbHat) return true;
        if (minimalHat && usbHat && report[5] >= 0x08 && report[8] <= 0x08 && report[8] != report[5])
            return report[8] < 0x10 && (report[8] & 0xF0) == 0;
        return report.Length >= 78 && minimalHat && !usbHat;
    }

    static bool ParseBluetoothMinimal78(ReadOnlySpan<byte> report, out PadSnapshot pad, out HidTouchEvent[] touches)
    {
        pad = new PadSnapshot { Connected = true, HidLive = true, IsDualSense = true };
        touches = Array.Empty<HidTouchEvent>();
        var (lx, ly) = StickMath.NormalizeHidStick(report[1], report[2]);
        var (rx, ry) = StickMath.NormalizeHidStick(report[3], report[4]);
        pad.LeftX = lx; pad.LeftY = ly; pad.RightX = rx; pad.RightY = ry;
        ApplyButtons(ref pad, report[5], report[6], report[7]);
        pad.LeftTrigger = StickMath.NormalizeHidTrigger(report[8]);
        pad.RightTrigger = StickMath.NormalizeHidTrigger(report[9]);
        if (pad.LeftTrigger >= 0.12) pad.L2Digital = true;
        if (pad.RightTrigger >= 0.12) pad.R2Digital = true;
        // Some 78-byte 0x01 buffers still carry USB-style touch after the minimal header.
        if (report.Length >= 41 && ((report[33] & 0x80) != 0 || report[33] != 0 || report[34] != 0))
        {
            FillTouch(report, 33, 0, ref pad, out touches);
        }
        return true;
    }

    static void FillTouch(ReadOnlySpan<byte> report, int off, double time, ref PadSnapshot pad, out HidTouchEvent[] touches)
    {
        var list = new List<HidTouchEvent>(2);
        for (int slot = 0; slot < 2; slot++)
        {
            int o = off + slot * 4;
            if (o + 3 >= report.Length) break;
            byte c = report[o];
            int rawX = report[o + 1] | ((report[o + 2] & 0x0F) << 8);
            int rawY = (report[o + 2] >> 4) | (report[o + 3] << 4);
            bool active = (c & 0x80) == 0 && !(c == 0 && rawX == 0 && rawY == 0);
            int tid = c & 0x7F;
            var (nx, ny) = TouchpadMath.NormalizeTouch(rawX, rawY);
            var contact = new TouchContact { Active = active, TouchId = tid, X = nx, Y = ny };
            if (slot == 0) pad.Touch0 = contact; else pad.Touch1 = contact;
            list.Add(new HidTouchEvent(slot, active, tid, nx, ny, time));
        }
        touches = list.ToArray();
    }

    static bool ParseShortBluetooth(ReadOnlySpan<byte> report, out PadSnapshot pad, out HidTouchEvent[] touches)
    {
        pad = new PadSnapshot { Connected = true, HidLive = true, IsDualSense = true };
        touches = Array.Empty<HidTouchEvent>();
        var (lx, ly) = StickMath.NormalizeHidStick(report[1], report[2]);
        var (rx, ry) = StickMath.NormalizeHidStick(report[3], report[4]);
        pad.LeftX = lx; pad.LeftY = ly; pad.RightX = rx; pad.RightY = ry;
        pad.LeftTrigger = StickMath.NormalizeHidTrigger(report[8]);
        pad.RightTrigger = StickMath.NormalizeHidTrigger(report[9]);
        ApplyButtons(ref pad, report[5], report[6], report[7]);
        return true;
    }

    static void ApplyButtons(ref PadSnapshot pad, byte b0, byte b1, byte b2)
    {
        int hat = b0 & 0x0F;
        pad.DpadUp = hat is 0 or 1 or 7;
        pad.DpadRight = hat is 1 or 2 or 3;
        pad.DpadDown = hat is 3 or 4 or 5;
        pad.DpadLeft = hat is 5 or 6 or 7;
        pad.Square = (b0 & 0x10) != 0;
        pad.Cross = (b0 & 0x20) != 0;
        pad.Circle = (b0 & 0x40) != 0;
        pad.Triangle = (b0 & 0x80) != 0;
        pad.L1 = (b1 & 0x01) != 0;
        pad.R1 = (b1 & 0x02) != 0;
        pad.L2Digital = (b1 & 0x04) != 0;
        pad.R2Digital = (b1 & 0x08) != 0;
        pad.Create = (b1 & 0x10) != 0;
        pad.Options = (b1 & 0x20) != 0;
        pad.L3 = (b1 & 0x40) != 0;
        pad.R3 = (b1 & 0x80) != 0;
        pad.Ps = (b2 & 0x01) != 0;
        pad.TouchpadClick = (b2 & 0x02) != 0;
        pad.Mute = (b2 & 0x04) != 0;
        pad.FnL = (b2 & 0x10) != 0;
        pad.FnR = (b2 & 0x20) != 0;
        pad.LeftPaddle = (b2 & 0x40) != 0;
        pad.RightPaddle = (b2 & 0x80) != 0;
        if (pad.LeftTrigger >= 0.12) pad.L2Digital = true;
        if (pad.RightTrigger >= 0.12) pad.R2Digital = true;
    }

    static bool TryParseUsbPayload(ReadOnlySpan<byte> payload, double time, out PadSnapshot pad, out HidTouchEvent[] touches)
    {
        pad = new PadSnapshot();
        touches = Array.Empty<HidTouchEvent>();
        if (payload.Length < 9) return false;
        bool hasTouch = payload.Length >= 40;
        return Fill(payload, 0, 32, hasTouch, time, bt: false, out pad, out touches);
    }

    static bool Fill(
        ReadOnlySpan<byte> report, int baseOff, int touchPayloadOff, bool hasTouch,
        double time, bool bt, out PadSnapshot pad, out HidTouchEvent[] touches)
    {
        pad = new PadSnapshot { Connected = true, HidLive = true, IsDualSense = true };
        touches = Array.Empty<HidTouchEvent>();

        if (report.Length < baseOff + 10) return false;

        var (lx, ly) = StickMath.NormalizeHidStick(report[baseOff + 0], report[baseOff + 1]);
        var (rx, ry) = StickMath.NormalizeHidStick(report[baseOff + 2], report[baseOff + 3]);
        pad.LeftX = lx; pad.LeftY = ly; pad.RightX = rx; pad.RightY = ry;
        pad.LeftTrigger = StickMath.NormalizeHidTrigger(report[baseOff + 4]);
        pad.RightTrigger = StickMath.NormalizeHidTrigger(report[baseOff + 5]);
        ApplyButtons(ref pad, report[baseOff + 7], report[baseOff + 8], report[baseOff + 9]);

        if (!hasTouch) return true;

        int off = touchPayloadOff;
        // If the caller passed a buffer without report ID, USB touch sits at 32; with ID, USB is 33.
        if (!bt && report.Length > 0 && report[0] == 0x01) off = 1 + 32;
        if (bt && report.Length > 0 && report[0] == 0x31) off = 1 + 33;
        FillTouch(report, off, time, ref pad, out touches);
        return true;
    }
}

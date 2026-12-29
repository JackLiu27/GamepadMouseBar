using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal static class XInputReader
{
    const ushort DPAD_UP = 0x0001;
    const ushort DPAD_DOWN = 0x0002;
    const ushort DPAD_LEFT = 0x0004;
    const ushort DPAD_RIGHT = 0x0008;
    const ushort START = 0x0010;
    const ushort BACK = 0x0020;
    const ushort LEFT_THUMB = 0x0040;
    const ushort RIGHT_THUMB = 0x0080;
    const ushort LEFT_SHOULDER = 0x0100;
    const ushort RIGHT_SHOULDER = 0x0200;
    const ushort A = 0x1000;
    const ushort B = 0x2000;
    const ushort X = 0x4000;
    const ushort Y = 0x8000;

    static bool _use14 = true;
    static bool _probed;

    public static int ConnectedCount()
    {
        int n = 0;
        for (int i = 0; i < 4; i++)
            if (TryGet(i, out _)) n++;
        return n;
    }

    public static List<PadSnapshot> ReadAll()
    {
        var pads = new List<PadSnapshot>();
        for (int i = 0; i < 4; i++)
        {
            if (!TryGet(i, out var state)) continue;
            pads.Add(FromState(i, state));
        }
        return pads;
    }

    public static bool TryReadMerged(out PadSnapshot pad)
    {
        var pads = ReadAll();
        pad = PadMerge.Merge(pads);
        return pads.Count > 0;
    }

    static PadSnapshot FromState(int index, Native.XINPUT_STATE state)
    {
        var g = state.Gamepad;
        var (lx, ly) = StickMath.NormalizeXInputStick(g.sThumbLX, g.sThumbLY);
        var (rx, ry) = StickMath.NormalizeXInputStick(g.sThumbRX, g.sThumbRY);
        var pad = new PadSnapshot
        {
            Connected = true,
            Id = "xinput:" + index,
            Name = "XInput " + (index + 1),
            LeftX = lx,
            LeftY = ly,
            RightX = rx,
            RightY = ry,
            LeftTrigger = g.bLeftTrigger / 255.0,
            RightTrigger = g.bRightTrigger / 255.0,
            DpadUp = (g.wButtons & DPAD_UP) != 0,
            DpadDown = (g.wButtons & DPAD_DOWN) != 0,
            DpadLeft = (g.wButtons & DPAD_LEFT) != 0,
            DpadRight = (g.wButtons & DPAD_RIGHT) != 0,
            Cross = (g.wButtons & A) != 0,
            Circle = (g.wButtons & B) != 0,
            Square = (g.wButtons & X) != 0,
            Triangle = (g.wButtons & Y) != 0,
            L1 = (g.wButtons & LEFT_SHOULDER) != 0,
            R1 = (g.wButtons & RIGHT_SHOULDER) != 0,
            Create = (g.wButtons & BACK) != 0,
            Options = (g.wButtons & START) != 0,
            L3 = (g.wButtons & LEFT_THUMB) != 0,
            R3 = (g.wButtons & RIGHT_THUMB) != 0,
        };
        pad.L2Digital = pad.LeftTrigger >= 0.12;
        pad.R2Digital = pad.RightTrigger >= 0.12;
        return pad;
    }

    static bool TryGet(int index, out Native.XINPUT_STATE state)
    {
        state = default;
        try
        {
            if (!_probed)
            {
                _probed = true;
                try { Native.XInputGetState14(0, out _); _use14 = true; }
                catch { _use14 = false; }
            }
            int rc = _use14 ? Native.XInputGetState14(index, out state) : Native.XInputGetState910(index, out state);
            return rc == 0;
        }
        catch
        {
            try
            {
                _use14 = false;
                return Native.XInputGetState910(index, out state) == 0;
            }
            catch { return false; }
        }
    }
}

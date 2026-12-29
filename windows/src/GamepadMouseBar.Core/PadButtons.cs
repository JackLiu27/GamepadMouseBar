namespace GamepadMouseBar.Core;

/// <summary>One bit per digital control (same layout as the macOS PadButtons).</summary>
public static class PadButtons
{
    public const uint Cross = 1u << 0;
    public const uint Circle = 1u << 1;
    public const uint Square = 1u << 2;
    public const uint Triangle = 1u << 3;
    public const uint L1 = 1u << 4;
    public const uint R1 = 1u << 5;
    public const uint L3 = 1u << 6;
    public const uint R3 = 1u << 7;
    public const uint Up = 1u << 8;
    public const uint Down = 1u << 9;
    public const uint Left = 1u << 10;
    public const uint Right = 1u << 11;
    public const uint Options = 1u << 12;
    public const uint Create = 1u << 13;
    public const uint TouchpadClick = 1u << 14;
    public const uint Touching = 1u << 15;
    public const uint Mute = 1u << 16;
    public const uint LeftPaddle = 1u << 17;
    public const uint RightPaddle = 1u << 18;
    public const uint FnL = 1u << 19;
    public const uint FnR = 1u << 20;
    public const uint Ps = 1u << 21;

    public const uint Dpad = Up | Down | Left | Right;
    public const uint Fn = FnL | FnR;
    /// <summary>Buttons an XInput copy of a DualSense also reports.</summary>
    public const uint XInputVisible = Cross | Circle | Square | Triangle | L1 | R1 | L3 | R3 | Dpad | Options | Create;
}

/// <summary>
/// Keeps the DualSense Edge's native Fn + △○✕□ profile switching collision-free: while Fn is
/// held, a face button, Options or Create that goes down is held back until it is released, even
/// if Fn is let go first. Buttons already down when Fn went down are left alone (their own gesture
/// code cancels release actions). The d-pad stays live for the Fn + ↑↓←→ app slots.
/// Same rules as the macOS FnGuard (Sources/padlogic.swift).
/// </summary>
public sealed class FnGuard
{
    public const uint Guarded = PadButtons.Cross | PadButtons.Circle | PadButtons.Square
        | PadButtons.Triangle | PadButtons.Options | PadButtons.Create;

    uint _previous, _latched;

    /// <summary>Something other than the d-pad was pressed during the current Fn hold.</summary>
    public bool ComboUsed { get; private set; }

    public uint Filter(uint mask, bool fnHeld)
    {
        uint rising = mask & ~_previous;
        _previous = mask;
        if (fnHeld)
        {
            _latched |= rising & Guarded;
            if ((rising & ~(PadButtons.Dpad | PadButtons.Fn)) != 0) ComboUsed = true;
        }
        else ComboUsed = false;
        _latched &= mask;
        return mask & ~_latched;
    }

    public bool IsHeldBack(uint bit) => (_latched & bit) != 0;

    /// <summary>Runs the guard on one pad and clears the buttons it holds back.</summary>
    public void Apply(PadSnapshot pad)
    {
        uint mask = pad.ButtonMask;
        uint blocked = mask & ~Filter(mask, pad.FnL || pad.FnR);
        if (blocked == 0) return;
        if ((blocked & PadButtons.Cross) != 0) pad.Cross = false;
        if ((blocked & PadButtons.Circle) != 0) pad.Circle = false;
        if ((blocked & PadButtons.Square) != 0) pad.Square = false;
        if ((blocked & PadButtons.Triangle) != 0) pad.Triangle = false;
        if ((blocked & PadButtons.Options) != 0) pad.Options = false;
        if ((blocked & PadButtons.Create) != 0) pad.Create = false;
    }
}

/// <summary>One <see cref="FnGuard"/> per pad id.</summary>
public sealed class FnGuards
{
    readonly Dictionary<string, FnGuard> _guards = new(StringComparer.Ordinal);

    public FnGuard For(string id)
    {
        if (!_guards.TryGetValue(id, out var g)) _guards[id] = g = new FnGuard();
        return g;
    }

    public void KeepOnly(IReadOnlyCollection<string> ids)
    {
        foreach (var id in _guards.Keys.Where(k => !ids.Contains(k)).ToList()) _guards.Remove(id);
    }
}

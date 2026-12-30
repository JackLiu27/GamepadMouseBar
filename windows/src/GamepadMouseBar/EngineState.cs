using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Immutable view of the engine, published by the engine thread after every tick that changed
/// something. The UI thread (tray, menus) only ever reads this; it never touches engine fields.
/// <see cref="Config"/> is a private copy.
/// </summary>
internal sealed record EngineState(
    bool IsActive,
    string StatusText,
    string ConnectedControllers,
    bool ManualPaused,
    bool KeyboardOpen,
    AppConfig Config)
{
    /// <summary>Per controller: seat, transport and capability lines (for the tray menu).</summary>
    public IReadOnlyList<PadStatus> Pads { get; init; } = Array.Empty<PadStatus>();
    public bool ConsoleOpen { get; init; }
    public string RelayLastReceived { get; init; } = "";

    public static EngineState Initial(AppConfig config) =>
        new(false, "Starting", "None", false, false, config.Clone());
}

internal sealed record CapabilityLine(string Text, bool Usable);

internal sealed record PadStatus(int Seat, string Name, string Transport, bool MouseMode,
    IReadOnlyList<CapabilityLine> Capabilities, bool ControllerMic)
{
    public string Id { get; init; } = "";
    public bool Primary { get; init; }
    public bool WiredClass { get; init; }
    public bool EdgeExtras { get; init; }
    public string EdgeReason { get; init; } = "";
    public CapabilityReason EdgeReasonKind { get; init; }
    public bool HdHaptics { get; init; }
    public IReadOnlyList<string> UsableTags { get; init; } = Array.Empty<string>();
}

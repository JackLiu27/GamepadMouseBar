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
    public static EngineState Initial(AppConfig config) =>
        new(false, "Starting", "None", false, false, config.Clone());
}

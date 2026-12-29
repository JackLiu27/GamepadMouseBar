namespace GamepadMouseBar;

internal sealed class CheatSheetForm : Form
{
    public CheatSheetForm()
    {
        Text = "GamepadMouseBar — Control Cheat Sheet";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(640, 720);
        MinimumSize = new Size(520, 480);
        Font = new Font("Segoe UI", 10f);
        BackColor = Color.FromArgb(28, 31, 38);
        ForeColor = Color.White;

        var box = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(28, 31, 38),
            ForeColor = Color.White,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Consolas", 10.5f),
            Text = Sheet
        };
        Controls.Add(box);
    }

    const string Sheet =
@"MOUSE MODE
  Left stick          Move cursor (144 Hz, 9% circular deadzone)
  Right stick         Smooth scroll
  ✕                   Left click / drag
  ○                   Right click
  △                   Toggle on-screen keyboard
  □                   Browser back (Alt+Left)
  D-pad ↑/↓           Page Up / Page Down
  D-pad ←/→           Volume down / up
  L1 short tap        Minimize window
  R1 short tap        Alt+Tab switcher
  L2                  Show Desktop (Win+D)
  R2                  Play / Pause
  Mic / Create hold 2s / Left paddle   Voice Typing (Win+H)
  Options hold 2s / Right paddle       Toggle mouse / gamepad mode
  Create short tap    Close tab/window (Ctrl+W in browsers, else Alt+F4)
  Create hold ≥0.55s  Quit app (Alt+F4; never Explorer / Desktop / self)
  Options short       Fullscreen toggle (F11 enter; Esc then F11 to exit)
  Options hold 2.0s   Toggle mouse mode on/off (works during games)
  Create+Options 0.6s Pause / Resume

FULLSCREEN VIDEO (browser / player)
  D-pad ←/→           Seek
  D-pad ↑/↓           Volume up / down

ALT+TAB SWITCHER (after R1)
  D-pad               Move selection
  ✕                   Confirm
  ○                   Cancel

DUALSENSE TOUCHPAD
  1 finger            Move cursor (MacBook-style acceleration)
  1-finger tap        Left click
  Press pad           Click / drag (2 fingers → right click)
  2-finger tap        Right click
  2 fingers up/down   Natural scroll with momentum
  2-finger swipe →/←  Browser back / forward

DUALSENSE EDGE (defaults)
  Left back paddle    Browser Back
  Right back paddle   Browser Forward
  FnL                 Toggle keyboard
  FnR                 Toggle pause
  L3 / R3             Optional (config / tray); useful when Vibepollo
                      maps Edge paddles onto L3/R3

ON-SCREEN KEYBOARD (△)
  Stick / D-pad       Move highlight
  ✕                   Type
  □                   Backspace
  R1                  Space
  L1                  One-shot Shift
  L2                  Switch input language (Win+Space)
  R2 / Options        Enter
  R3                  Flip top / bottom
  ○ / △               Close

AUTO-PAUSE
  Steam RunningAppID, fullscreen / borderless games,
  config pauseProcesses, or manual pause.
  Fullscreen YouTube / Netflix stay active in video D-pad mode.
";
}

using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal sealed class TrayApp : ApplicationContext
{
    readonly Form _hidden;
    readonly NotifyIcon _tray;
    readonly Engine _engine;
    readonly string _configDir;
    readonly Icon _iconActive;
    readonly Icon _iconPaused;
    CheatSheetForm? _cheat;
    readonly System.Windows.Forms.Timer _uiTimer;

    public TrayApp(AppConfig config, string configDir, string configPath)
    {
        _configDir = configDir;
        _hidden = new Form
        {
            ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.None,
            Opacity = 0,
            Size = new Size(1, 1),
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000)
        };
        _hidden.Load += (_, _) => _hidden.Hide();
        _ = _hidden.Handle;

        _iconActive = MakeIcon(active: true);
        _iconPaused = MakeIcon(active: false);
        _engine = new Engine(_hidden, config, configPath);
        _engine.StateChanged += RefreshTray;

        _tray = new NotifyIcon
        {
            Visible = true,
            Icon = _iconActive,
            Text = "GamepadMouseBar"
        };
        _tray.ContextMenuStrip = new ContextMenuStrip();
        _tray.ContextMenuStrip.Opening += (_, _) => BuildMenu();
        _tray.DoubleClick += (_, _) => _engine.ToggleManualPause();

        _uiTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _uiTimer.Tick += (_, _) => RefreshTray();
        _uiTimer.Start();

        _engine.Start();
        RefreshTray();
        Logger.Write("tray ready");
    }

    /// <summary>
    /// UI thread. Reads only the engine's immutable snapshot; every click posts a command that the
    /// cursor thread applies at its next tick.
    /// </summary>
    void BuildMenu()
    {
        var state = _engine.State;
        var cfg = state.Config;
        var menu = _tray.ContextMenuStrip!;
        menu.Items.Clear();
        menu.Items.Add(new ToolStripMenuItem("Status: " + state.StatusText) { Enabled = false });
        menu.Items.Add(new ToolStripMenuItem("Controllers: " + state.ConnectedControllers) { Enabled = false });
        menu.Items.Add(ControllersMenu(state));
        menu.Items.Add(new ToolStripSeparator());

        var sens = new ToolStripMenuItem("Touchpad Sensitivity: " + TouchpadMath.MenuTitle(cfg.Preset));
        foreach (TouchpadSensitivityPreset p in Enum.GetValues<TouchpadSensitivityPreset>())
        {
            var item = new ToolStripMenuItem(TouchpadMath.MenuTitle(p)) { Checked = p == cfg.Preset, Tag = p };
            item.Click += (_, _) => _engine.SetPreset((TouchpadSensitivityPreset)item.Tag!);
            sens.DropDownItems.Add(item);
        }
        menu.Items.Add(sens);

        var speed = new ToolStripMenuItem("Cursor Speed: " + cfg.CursorSpeedMultiplier.ToString("0.##") + "x");
        foreach (double mul in StickMath.CursorSpeedPresets)
        {
            var item = new ToolStripMenuItem(mul.ToString("0.##") + "x")
            {
                Checked = Math.Abs(cfg.CursorSpeedMultiplier - mul) < 0.001,
                Tag = mul
            };
            item.Click += (_, _) => _engine.SetCursorSpeedMultiplier((double)item.Tag!);
            speed.DropDownItems.Add(item);
        }
        menu.Items.Add(speed);

        var curve = new ToolStripMenuItem("Response Curve: " + StickMath.ResponseCurveLabel(cfg.ResponseCurve));
        foreach (string choice in StickMath.ResponseCurves)
        {
            var item = new ToolStripMenuItem(StickMath.ResponseCurveLabel(choice))
            {
                Checked = StickMath.NormalizeResponseCurve(cfg.ResponseCurve) == choice,
                Tag = choice
            };
            item.Click += (_, _) => _engine.SetResponseCurve((string)item.Tag!);
            curve.DropDownItems.Add(item);
        }
        menu.Items.Add(curve);

        menu.Items.Add(BindMenu("Left Back Paddle", "leftPaddle", cfg.EdgeLeftPaddle));
        menu.Items.Add(BindMenu("Right Back Paddle", "rightPaddle", cfg.EdgeRightPaddle));
        menu.Items.Add(BindMenu("FnL", "fnL", cfg.EdgeFnL));
        menu.Items.Add(BindMenu("FnR", "fnR", cfg.EdgeFnR));
        menu.Items.Add(FnShortcutsMenu());
        menu.Items.Add(BindMenu("L3 (keyboard closed)", "l3", cfg.L3));
        menu.Items.Add(BindMenu("R3 (keyboard closed)", "r3", cfg.R3));

        var sounds = new ToolStripMenuItem("UI Sounds") { Checked = cfg.UiSounds };
        sounds.Click += (_, _) => _engine.SetUiSounds(!cfg.UiSounds);
        menu.Items.Add(sounds);
        var haptics = new ToolStripMenuItem("Haptic Feedback") { Checked = cfg.Haptics };
        haptics.Click += (_, _) => _engine.SetHaptics(!cfg.Haptics);
        menu.Items.Add(haptics);

        bool start = StartupRegistration.IsEnabled();
        var startup = new ToolStripMenuItem("Start with Windows") { Checked = start };
        startup.Click += (_, _) =>
        {
            bool next = !StartupRegistration.IsEnabled();
            StartupRegistration.SetEnabled(next);
            _engine.SetStartWithWindows(next);
        };
        menu.Items.Add(startup);

        menu.Items.Add("Control Cheat Sheet", null, (_, _) => ShowCheat());
        menu.Items.Add(state.IsActive ? "Pause Gamepad Mouse" : "Resume Gamepad Mouse", null, (_, _) => _engine.ToggleManualPause());
        menu.Items.Add("Toggle On-Screen Keyboard (△)", null, (_, _) => _engine.ToggleKeyboardFromMenu());
        menu.Items.Add("Open Config Folder", null, (_, _) =>
        {
            Directory.CreateDirectory(_configDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _configDir,
                UseShellExecute = true
            });
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit GamepadMouseBar", null, (_, _) => ExitThread());
    }

    /// <summary>One entry per controller: seat, transport, mode and capability lines. Enhanced features
    /// that need DS5Dongle / USB stay visible, disabled, with the reason.</summary>
    static ToolStripMenuItem ControllersMenu(EngineState state)
    {
        bool chinese = System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var root = new ToolStripMenuItem(chinese ? "手柄与能力" : "Controllers & Capabilities");
        if (state.Pads.Count == 0)
            root.DropDownItems.Add(new ToolStripMenuItem(chinese ? "没有手柄" : "No controller") { Enabled = false });
        foreach (var pad in state.Pads)
        {
            string seat = pad.Seat > 0 ? pad.Seat + "P · " : "";
            string mode = pad.MouseMode ? (chinese ? "鼠标" : "Mouse") : (chinese ? "手柄" : "Gamepad");
            var item = new ToolStripMenuItem(seat + pad.Name + " · " + pad.Transport + (pad.Capabilities.Count > 0 ? " · " + mode : ""));
            foreach (var line in pad.Capabilities)
                item.DropDownItems.Add(new ToolStripMenuItem(line.Text) { Enabled = false, Checked = line.Usable });
            if (pad.ControllerMic)
            {
                item.DropDownItems.Add(new ToolStripSeparator());
                var mic = new ToolStripMenuItem(chinese ? "语音输入使用系统默认麦克风：在「声音」设置里选择手柄麦克风…" : "Voice Typing uses the default mic: choose the controller in Sound settings…");
                mic.Click += (_, _) => OpenUri("ms-settings:sound");
                item.DropDownItems.Add(mic);
            }
            root.DropDownItems.Add(item);
        }
        return root;
    }

    static void OpenUri(string uri)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = uri, UseShellExecute = true }); }
        catch (Exception ex) { Logger.Write("open " + uri + " failed: " + ex.Message); }
    }

    ToolStripMenuItem FnShortcutsMenu()
    {
        var root = new ToolStripMenuItem("Fn Shortcuts");
        foreach (var slot in FnShortcuts.Slots)
        {
            string current = _engine.State.Config.FnShortcuts.TryGetValue(slot, out var path) ? path : "";
            var item = new ToolStripMenuItem(FnShortcuts.MenuLabel(slot) + "  " + FnShortcuts.DisplayName(current));
            var captured = slot;
            var choose = new ToolStripMenuItem("Choose Application…");
            choose.Click += (_, _) => ChooseFnShortcut(captured);
            var clear = new ToolStripMenuItem("Clear") { Enabled = !string.IsNullOrWhiteSpace(current) };
            clear.Click += (_, _) => _engine.SetFnShortcut(captured, null);
            item.DropDownItems.Add(choose);
            item.DropDownItems.Add(clear);
            root.DropDownItems.Add(item);
        }
        return root;
    }

    void ChooseFnShortcut(string slot)
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Choose an app for " + FnShortcuts.MenuLabel(slot),
            Filter = "Applications (*.exe;*.lnk)|*.exe;*.lnk|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        string start = Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
        if (string.IsNullOrWhiteSpace(start) || !Directory.Exists(start))
            start = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(start) && Directory.Exists(start))
            dialog.InitialDirectory = start;
        if (dialog.ShowDialog(_hidden) == DialogResult.OK)
            _engine.SetFnShortcut(slot, dialog.FileName);
    }

    ToolStripMenuItem BindMenu(string title, string which, string current)
    {
        var root = new ToolStripMenuItem(title + ": " + PadActions.Label(current));
        void Add(string action)
        {
            var item = new ToolStripMenuItem(PadActions.Label(action)) { Checked = current == action, Tag = action };
            item.Click += (_, _) => _engine.SetBinding(which, (string)item.Tag!);
            root.DropDownItems.Add(item);
        }
        Add(PadActions.None);
        Add(PadActions.BrowserBack);
        Add(PadActions.BrowserForward);
        Add(PadActions.ToggleKeyboard);
        Add(PadActions.TogglePause);
        Add(PadActions.VoiceTyping);
        Add(PadActions.ToggleMode);
        root.DropDownItems.Add(new ToolStripSeparator());
        var presets = new ToolStripMenuItem("Quick presets");
        var p1 = new ToolStripMenuItem("L3 = Back, R3 = Forward (Vibepollo Edge)");
        p1.Click += (_, _) => { _engine.SetBinding("l3", PadActions.BrowserBack); _engine.SetBinding("r3", PadActions.BrowserForward); };
        var p2 = new ToolStripMenuItem("Clear L3 / R3");
        p2.Click += (_, _) => { _engine.SetBinding("l3", PadActions.None); _engine.SetBinding("r3", PadActions.None); };
        presets.DropDownItems.Add(p1);
        presets.DropDownItems.Add(p2);
        root.DropDownItems.Add(presets);
        return root;
    }

    void ShowCheat()
    {
        if (_cheat == null || _cheat.IsDisposed) _cheat = new CheatSheetForm();
        _cheat.Show();
        _cheat.BringToFront();
    }

    void RefreshTray()
    {
        var state = _engine.State;
        bool active = state.IsActive;
        _tray.Icon = active ? _iconActive : _iconPaused;
        string tip = "GamepadMouseBar — " + state.StatusText;
        if (tip.Length > 63) tip = tip[..63];
        _tray.Text = tip;
    }

    static Icon MakeIcon(bool active)
    {
        var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        var body = active ? Color.FromArgb(240, 240, 245) : Color.FromArgb(120, 130, 140);
        using var b = new SolidBrush(body);
        using var p = new Pen(active ? Color.FromArgb(40, 140, 255) : Color.FromArgb(90, 90, 96), 2f);
        g.FillEllipse(b, 10, 3, 12, 16);
        g.DrawEllipse(p, 10, 3, 12, 16);
        Point[] arrow = { new(8, 18), new(16, 30), new(20, 22), new(26, 26), new(22, 16) };
        g.FillPolygon(b, arrow);
        if (active)
        {
            using var m = new Pen(Color.FromArgb(40, 140, 255), 2f);
            g.DrawLine(m, 3, 8, 8, 8);
            g.DrawLine(m, 2, 13, 8, 13);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    protected override void ExitThreadCore()
    {
        _uiTimer.Stop();
        _tray.Visible = false;
        _engine.Dispose();
        _tray.Dispose();
        _hidden.Dispose();
        base.ExitThreadCore();
    }
}

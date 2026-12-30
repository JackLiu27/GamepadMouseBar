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
    readonly ConsoleHost _console;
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
        _console = new ConsoleHost(_engine);
        _engine.ConsoleUi = _console;
        _console.ExitApp = ExitThread;
        _tray.DoubleClick += (_, _) => _console.Toggle();

        _uiTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _uiTimer.Tick += (_, _) => RefreshTray();
        _uiTimer.Start();

        _engine.Start();
        // Vibepollo re-creates its virtual display on stream exit / re-entry: resync the cursor.
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        RefreshTray();
        Logger.Write("tray ready");
    }

    /// <summary>
    /// Slim tray: status line, Open Control Console, Pause / Resume, Quit. Every setting lives in the
    /// console (ConsoleUi.cs). UI thread; reads only the engine's immutable snapshot.
    /// </summary>
    void BuildMenu()
    {
        var state = _engine.State;
        bool zh = System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var menu = _tray.ContextMenuStrip!;
        menu.Items.Clear();
        foreach (var (kind, text) in SlimMenu.Entries(state.StatusText, paused: state.ManualPaused || !state.IsActive, zh))
        {
            switch (kind)
            {
                case SlimMenuKind.Status:
                    menu.Items.Add(new ToolStripMenuItem(text) { Enabled = false });
                    menu.Items.Add(new ToolStripSeparator());
                    break;
                case SlimMenuKind.OpenConsole:
                    menu.Items.Add(new ToolStripMenuItem(text, null, (_, _) => _console.Show(null, true)) { Font = new Font(menu.Font, FontStyle.Bold) });
                    break;
                case SlimMenuKind.PauseResume:
                    menu.Items.Add(text, null, (_, _) => _engine.ToggleManualPause());
                    menu.Items.Add(new ToolStripSeparator());
                    break;
                case SlimMenuKind.Quit:
                    AddInputServiceMenu(menu, zh);
                    menu.Items.Add(text, null, (_, _) => ExitThread());
                    break;
            }
        }
    }

    /// <summary>
    /// Optional "Secure Desktop Input Service" submenu: status (a cheap, cached SCM query that needs no
    /// elevation) plus Install / Uninstall, which ask for UAC only when clicked.
    /// </summary>
    void AddInputServiceMenu(ContextMenuStrip menu, bool zh)
    {
        var (state, needsUpdate) = InputServiceInstaller.Status();
        bool installed = state != InputServiceState.NotInstalled;
        var root = new ToolStripMenuItem(InputServiceText.MenuLabel(state, zh));
        root.DropDownItems.Add(new ToolStripMenuItem(InputServiceText.Detail(state, zh, needsUpdate)) { Enabled = false });
        root.DropDownItems.Add(new ToolStripSeparator());
        root.DropDownItems.Add(InputServiceText.Install(zh, installed), null, (_, _) => ChangeInputService(true, zh));
        if (installed) root.DropDownItems.Add(InputServiceText.Uninstall(zh), null, (_, _) => ChangeInputService(false, zh));
        menu.Items.Add(root);
        menu.Items.Add(new ToolStripSeparator());
    }

    async void ChangeInputService(bool install, bool zh)
    {
        try
        {
            var result = await Task.Run(() => InputServiceInstaller.Change(install));
            string message = result switch
            {
                ElevationHelper.RunResult.Ok => InputServiceText.Done(install, zh),
                ElevationHelper.RunResult.Cancelled => PrivilegeText.UacCancelled(zh),
                _ => InputServiceText.Failed(install, zh)
            };
            _tray.ShowBalloonTip(4000, "GamepadMouseBar", message, result == ElevationHelper.RunResult.Failed ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        catch (Exception ex) { Logger.Write("input service change failed: " + ex.Message); }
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

    void OnDisplaySettingsChanged(object? sender, EventArgs e) => _engine.OnEnvironmentChanged("display settings changed");
    void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e) => _engine.OnEnvironmentChanged("session " + e.Reason);
    void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) _engine.OnEnvironmentChanged("resume");
    }

    protected override void ExitThreadCore()
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _uiTimer.Stop();
        _tray.Visible = false;
        _engine.Dispose();
        _tray.Dispose();
        _hidden.Dispose();
        base.ExitThreadCore();
    }
}

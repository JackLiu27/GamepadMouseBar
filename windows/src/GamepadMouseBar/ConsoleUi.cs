using GamepadMouseBar.Core;
using W = System.Windows;
using WC = System.Windows.Controls;
using WM = System.Windows.Media;
using WI = System.Windows.Input;

namespace GamepadMouseBar;

// Control Console (Windows): WPF, built in code, hosted on the WinForms UI thread next to the tray.
// Never takes focus from the foreground app (WS_EX_NOACTIVATE). Content is rebuilt from the engine's
// read-only EngineState snapshot; every change goes back to the engine as a posted command.

internal enum CellKind { Toggle, Chip, Action, Info, Slot }

internal sealed record ConsoleCell(string Id, string Title, string Detail = "", CellKind Kind = CellKind.Action,
    bool On = false, ConsoleScopeKind Scope = ConsoleScopeKind.Global, string PadId = "", bool Available = true,
    string Reason = "", int Row = 0, int Column = 0)
{
    public ConsoleItem Item => new(Id, Row, Column, Kind == CellKind.Info ? ConsoleScopeKind.ReadOnly : Scope, PadId, Available);
}

internal enum SectionStyle { Cards, Chips, Cross }

internal sealed record ConsoleSection(string Title, IReadOnlyList<ConsoleCell> Cells, SectionStyle Style = SectionStyle.Cards);

/// <summary>UI thread only.</summary>
internal sealed class ConsoleHost
{
    readonly Engine _engine;
    readonly ConsoleController _ctl = new();
    ConsoleWindow? _window;
    List<ConsoleSection> _sections = new();
    List<(string Name, string Path)> _pickerApps = new();
    string _message = "";
    bool _startupBusy;

    /// <summary>Quits the app cleanly (TrayApp.ExitThread). Used after relaunching elevated.</summary>
    public Action? ExitApp { get; set; }
    readonly bool _zh = System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public ConsoleHost(Engine engine)
    {
        _engine = engine;
        _engine.StateChanged += () => { if (IsOpen && _ctl.PickerSlot == null) Render(); };
    }

    public bool IsOpen => _window?.IsVisible == true;

    public void Toggle()
    {
        if (IsOpen) Hide("tray"); else Show(null, true);
    }

    public void Show(string? padId, bool primary)
    {
        _ = padId; _ = primary;
        if (IsOpen) return;
        _window ??= new ConsoleWindow(_zh, ClickActivate, t => { if (_ctl.PickerSlot == null) { _ctl.Navigator.Select(t); Render(); } }, () => Hide("close button"));
        _ctl.PickerSlot = null;
        _message = "";
        Render();
        _window.IsVisibleChanged -= OnVisibleChanged;
        _window.IsVisibleChanged += OnVisibleChanged;
        _window.Show();
        _engine.SetConsoleOpen(true);
        Logger.Write("console: shown " + (padId != null ? "by " + padId : "from the tray"));
    }

    /// <summary>However the window disappears, the engine must stop suppressing mouse input.</summary>
    void OnVisibleChanged(object sender, W.DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) _engine.SetConsoleOpen(false);
    }

    /// <summary>Mouse on the PC itself: full rights, but unavailable / info cards do nothing.</summary>
    void ClickActivate(string id)
    {
        var cell = _sections.SelectMany(x => x.Cells).FirstOrDefault(c => c.Id == id);
        if (cell == null || cell.Kind == CellKind.Info || !cell.Available) return;
        _ctl.Navigator.Focus(id);
        Activate(id, null, true);
    }

    public void Hide(string reason)
    {
        if (_window == null || !_window.IsVisible) return;
        _window.Hide();
        _ctl.PickerSlot = null;
        _engine.SetConsoleOpen(false);
        Logger.Write("console: hidden (" + reason + ")");
    }

    public void Handle(ConsoleInput input, string padId, bool primary)
    {
        if (!IsOpen) return;
        var items = _sections.SelectMany(s => s.Cells.Select(c => c.Item)).ToList();
        var outcome = _ctl.Handle(input, items, padId, primary, _zh);
        switch (outcome.Kind)
        {
            case ConsoleOutcomeKind.Moved: _message = ""; _window?.SetFocus(_ctl.Navigator.FocusId, _message); break;
            case ConsoleOutcomeKind.TabChanged: _message = ""; Render(); break;
            case ConsoleOutcomeKind.Activate: _message = ""; Activate(outcome.Value, padId, primary); break;
            case ConsoleOutcomeKind.Denied: _message = outcome.Value; _window?.SetFocus(_ctl.Navigator.FocusId, _message); break;
            case ConsoleOutcomeKind.ClosePicker: Render(); break;
            case ConsoleOutcomeKind.BrowserNavigated: _message = BrowserProblem(); FocusBrowserEntry(); Render(); break;
            case ConsoleOutcomeKind.Close: Hide("controller"); break;
        }
    }

    // ---- Actions ----

    static readonly string[] BindingCycle =
    {
        PadActions.None, PadActions.BrowserBack, PadActions.BrowserForward, PadActions.ToggleKeyboard,
        PadActions.TogglePause, PadActions.VoiceTyping, PadActions.ToggleMode
    };

    void Activate(string id, string? editorPadId, bool primary)
    {
        _ = primary;
        var cfg = _engine.State.Config;
        if (id.StartsWith("pad.")) _engine.ToggleMouseMode(id[4..]);
        else if (id == "pause") _engine.ToggleManualPause();
        else if (id.StartsWith("speed.") && double.TryParse(id[6..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)) _engine.SetCursorSpeedMultiplier(v);
        else if (id.StartsWith("tp.") && Enum.TryParse<TouchpadSensitivityPreset>(id[3..], out var preset)) _engine.SetPreset(preset);
        else if (id.StartsWith("voice.")) _engine.SetVoiceTrigger(id[6..]);
        else if (id == "mic.settings") OpenUri("ms-settings:sound");
        else if (id.StartsWith("slot.")) { _ctl.PickerSlot = id[5..]; _pickerApps = StartMenuApps(); }
        else if (id == "pick.clear" && _ctl.PickerSlot is string clearSlot) { _engine.SetFnShortcut(clearSlot, null); _ctl.PickerSlot = null; }
        else if (id == "pick.browse" && _ctl.PickerSlot != null) { OpenBrowser(); }
        else if (id.StartsWith("browse.") && _ctl.PickerSlot is string browseSlot && _ctl.Browser is FileBrowser browser
                 && int.TryParse(id[7..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int entry))
        {
            if (browser.Activate(entry) is string picked) { _engine.SetFnShortcut(browseSlot, picked); _ctl.PickerSlot = null; }
            else { _message = BrowserProblem(); FocusBrowserEntry(); }
        }
        else if (id.StartsWith("pick.") && _ctl.PickerSlot is string slot) { _engine.SetFnShortcut(slot, id[5..]); _ctl.PickerSlot = null; }
        else if (id == "relay.toggle") _engine.SetEdgeRelay(!cfg.EdgeRelayEnabled, cfg.EdgeRelayPort, cfg.EdgeRelaySecret);
        else if (id == "fb.haptics") _engine.SetHaptics(!cfg.Haptics);
        else if (id == "fb.sounds") _engine.SetUiSounds(!cfg.UiSounds);
        else if (id == "fb.hud") _engine.SetHud(!cfg.HudEnabled);
        else if (id == "fb.test") _engine.PlayTest(editorPadId);
        else if (id.StartsWith("bind."))
        {
            string which = id[5..];
            string current = which switch
            {
                "leftPaddle" => cfg.EdgeLeftPaddle, "rightPaddle" => cfg.EdgeRightPaddle, "fnL" => cfg.EdgeFnL,
                "fnR" => cfg.EdgeFnR, "l3" => cfg.L3, _ => cfg.R3
            };
            int i = Array.IndexOf(BindingCycle, current);
            _engine.SetBinding(which, BindingCycle[(i + 1) % BindingCycle.Length]);
        }
        else if (id == "sys.startup") { ChangeStartup(StartupPlan.ToggleNormal(StartupRegistration.CurrentMode())); return; }
        else if (id == "priv.elevatedStartup") { ChangeStartup(StartupPlan.ToggleElevated(StartupRegistration.CurrentMode())); return; }
        else if (id == "priv.relaunch") { RelaunchElevated(); return; }
        else if (id == "priv.inputService") { ChangeInputService(); return; }
        else if (id == "sys.config") OpenUri(Path.GetDirectoryName(_engine.ConfigPath) ?? ".");
        else if (id == "sys.keyboard") { Hide("keyboard"); _engine.ToggleKeyboardFromMenu(); return; }
        // The engine applies commands on its next tick (≤ 4 ms); re-render once the new state is published.
        Render();
    }

    /// <summary>
    /// Switches between off / HKCU Run / elevated logon task (never two at once). Creating or removing
    /// the task may raise a UAC prompt, so the Task Scheduler change is off the UI thread.
    /// </summary>
    async void ChangeStartup(StartupMode next)
    {
        if (_startupBusy) return;
        _startupBusy = true;
        try
        {
            var from = StartupRegistration.CurrentMode();
            if (StartupPlan.NeedsAdmin(from, next) && !ElevationHelper.IsElevated)
            {
                _message = Z("请在 UAC 提示中选择「是」…", "Confirm the UAC prompt…");
                Render();
            }
            var result = await Task.Run(() => StartupRegistration.Apply(next));
            _message = result switch
            {
                ElevationHelper.RunResult.Ok => "",
                ElevationHelper.RunResult.Cancelled => PrivilegeText.UacCancelled(_zh),
                _ => Z("开机启动设置失败，详见日志", "Couldn't change startup; see the log")
            };
            if (result == ElevationHelper.RunResult.Ok) _engine.SetStartupMode(next);
        }
        catch (Exception ex)
        {
            Logger.Write("startup change failed: " + ex.Message);
            _message = Z("开机启动设置失败，详见日志", "Couldn't change startup; see the log");
        }
        finally { _startupBusy = false; }
        Render();
    }

    /// <summary>Installs (or reinstalls / starts) the input service when it isn't running, otherwise removes it.</summary>
    async void ChangeInputService()
    {
        if (_startupBusy) return;
        _startupBusy = true;
        var svc = InputServiceInstaller.Status();
        // Not running, out of date / incompatible, or its worker not answering: (re)install fixes it.
        bool install = svc.State != InputServiceState.Running || svc.NeedsUpdate || svc.Health == InputServiceHealth.NotResponding;
        try
        {
            if (!ElevationHelper.IsElevated)
            {
                _message = Z("请在 UAC 提示中选择「是」…", "Confirm the UAC prompt…");
                Render();
            }
            var result = await Task.Run(() => InputServiceInstaller.Change(install));
            _message = result switch
            {
                ElevationHelper.RunResult.Ok => InputServiceText.Done(install, _zh),
                ElevationHelper.RunResult.Cancelled => PrivilegeText.UacCancelled(_zh),
                _ => InputServiceText.Failed(install, _zh)
            };
        }
        catch (Exception ex)
        {
            Logger.Write("input service change failed: " + ex.Message);
            _message = InputServiceText.Failed(install, _zh);
        }
        finally { _startupBusy = false; }
        Render();
    }

    void RelaunchElevated()
    {
        switch (ElevationHelper.RelaunchElevated())
        {
            case ElevationHelper.RunResult.Ok:
                // Keep running: the elevated instance asks us to yield once it is up (SingleInstance),
                // so a failed elevated start never leaves the couch with nothing running.
                _message = Z("正在以管理员权限重启…", "Restarting as administrator…");
                break;
            case ElevationHelper.RunResult.Cancelled:
                _message = PrivilegeText.UacCancelled(_zh);
                break;
            default:
                _message = Z("以管理员重启失败，详见日志", "Couldn't restart as administrator; see the log");
                break;
        }
        Render();
    }

    // ---- "Browse…": a controller-operable file list (FileBrowser), not a modal OpenFileDialog ----
    // The dialog could not be driven with a controller (the pad's input goes to the console while it
    // is open) and nothing could close it from the couch: a dead end. The list is ordinary console
    // cards: D-pad / stick to move, ✕ open / pick, ○ up a level (at the top: back to the app list),
    // Options closes the console. Every path out restores normal controller routing.

    void OpenBrowser()
    {
        _ctl.Browser = new FileBrowser(new DiskBrowserSource(_zh));
        _message = BrowserProblem();
        FocusBrowserEntry();
    }

    void FocusBrowserEntry()
    {
        if (_ctl.Browser is FileBrowser b && b.Entries.Count > 0)
            _ctl.Navigator.Focus("browse." + Math.Clamp(b.FocusIndex, 0, b.Entries.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    string BrowserProblem() => _ctl.Browser?.Problem is string p ? Z("无法完整列出：", "Can't list everything: ") + p : "";

    List<ConsoleSection> Browser(FileBrowser b)
    {
        var cells = new List<ConsoleCell>();
        for (int i = 0; i < b.Entries.Count; i++)
        {
            var e = b.Entries[i];
            string title = e.Kind switch
            {
                FileBrowserEntryKind.Up => Z("⬆ 上一级", "⬆ Up"),
                FileBrowserEntryKind.Place or FileBrowserEntryKind.Folder => "📁 " + e.Name,
                _ => e.Name,
            };
            string detail = e.Kind == FileBrowserEntryKind.Place ? e.Path : "";
            cells.Add(new ConsoleCell("browse." + i.ToString(System.Globalization.CultureInfo.InvariantCulture), title, detail, Row: i / 2, Column: i % 2));
        }
        string header = b.Directory ?? Z("此电脑", "This PC");
        return new() { new(header, cells) };
    }

    /// <summary>Well-known folders, then ready drives. Hidden / system entries are skipped.</summary>
    sealed class DiskBrowserSource : IFileBrowserSource
    {
        readonly bool _zh;
        public DiskBrowserSource(bool zh) => _zh = zh;

        public IReadOnlyList<(string Name, string Path)> Places()
        {
            var list = new List<(string, string)>();
            void Add(string zh, string en, Environment.SpecialFolder f)
            {
                try
                {
                    string p = Environment.GetFolderPath(f);
                    if (!string.IsNullOrEmpty(p) && Directory.Exists(p) && !list.Any(x => string.Equals(x.Item2, p, StringComparison.OrdinalIgnoreCase)))
                        list.Add((_zh ? zh : en, p));
                }
                catch { /* skip */ }
            }
            Add("桌面", "Desktop", Environment.SpecialFolder.DesktopDirectory);
            Add("开始菜单", "Start Menu", Environment.SpecialFolder.StartMenu);
            Add("开始菜单（所有用户）", "Start Menu (all users)", Environment.SpecialFolder.CommonStartMenu);
            Add("Program Files", "Program Files", Environment.SpecialFolder.ProgramFiles);
            Add("Program Files (x86)", "Program Files (x86)", Environment.SpecialFolder.ProgramFilesX86);
            try
            {
                string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (Directory.Exists(downloads)) list.Add((_zh ? "下载" : "Downloads", downloads));
            }
            catch { /* skip */ }
            foreach (var d in DriveInfo.GetDrives())
            {
                try { if (d.IsReady) list.Add((d.Name + (string.IsNullOrWhiteSpace(d.VolumeLabel) ? "" : " " + d.VolumeLabel), d.RootDirectory.FullName)); }
                catch { /* not ready */ }
            }
            return list;
        }

        static readonly EnumerationOptions Options = new()
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            RecurseSubdirectories = false,
        };

        public IEnumerable<string> Folders(string dir) => Directory.EnumerateDirectories(dir, "*", Options).Take(FileBrowser.MaxEntries + 1).ToList();
        public IEnumerable<string> Files(string dir) => Directory.EnumerateFiles(dir, "*", Options).Where(FileBrowser.IsPickable).Take(FileBrowser.MaxEntries + 1).ToList();
    }

    static List<(string Name, string Path)> StartMenuApps()
    {
        var result = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), Environment.GetFolderPath(Environment.SpecialFolder.StartMenu) })
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) || name.Contains("卸载")) continue;
                    if (seen.Add(name)) result.Add((name, lnk));
                }
            }
            catch { /* access denied below some folders */ }
        }
        return result.OrderBy(a => a.Item1, StringComparer.CurrentCultureIgnoreCase).Take(120).ToList();
    }

    static void OpenUri(string uri)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = uri, UseShellExecute = true }); }
        catch (Exception ex) { Logger.Write("open " + uri + " failed: " + ex.Message); }
    }

    // ---- Content ----

    void Render()
    {
        if (_window == null) return;
        _sections = BuildSections(_engine.State);
        var items = _sections.SelectMany(s => s.Cells.Select(c => c.Item)).ToList();
        _ctl.Navigator.Sync(items);
        string? picker = _ctl.PickerSlot == null ? null
            : (_zh ? "为 " + FnShortcuts.MenuLabel(_ctl.PickerSlot) + " 选择应用" : "App for " + FnShortcuts.MenuLabel(_ctl.PickerSlot))
              + (_ctl.Browser != null ? Z("（✕ 打开 / 选择  ○ 上一级）", " (✕ open / pick, ○ up)") : "");
        _window.Render(_ctl.Navigator.Tab, _sections, _ctl.Navigator.FocusId, _engine.State.StatusText, _message, picker);
    }

    List<ConsoleSection> BuildSections(EngineState s)
    {
        if (_ctl.PickerSlot != null) return _ctl.Browser is FileBrowser b ? Browser(b) : Picker();
        return _ctl.Navigator.Tab switch
        {
            ConsoleTab.Overview => Overview(s),
            ConsoleTab.Pointer => Pointer(s.Config),
            ConsoleTab.Voice => Voice(s),
            ConsoleTab.Launch => Launch(s),
            ConsoleTab.Feedback => Feedback(s),
            _ => Help(s.Config)
        };
    }

    string Z(string zh, string en) => _zh ? zh : en;

    List<ConsoleSection> Overview(EngineState s)
    {
        var cards = new List<ConsoleCell>();
        int i = 0;
        foreach (var p in s.Pads.Where(p => p.Id.Length > 0))
        {
            string detail = p.Transport + (p.UsableTags.Count > 0 ? "\n" + string.Join(" · ", p.UsableTags) : "");
            if (!p.EdgeExtras && p.EdgeReasonKind is CapabilityReason.EdgeNotForwarded or CapabilityReason.StreamDependsOnHost)
                detail += "\n" + Z("Fn / 背键：", "Fn / paddles: ") + p.EdgeReason;
            cards.Add(new ConsoleCell("pad." + p.Id, (p.Seat > 0 ? p.Seat + "P  " : "") + p.Name, detail, CellKind.Toggle, p.MouseMode,
                ConsoleScopeKind.Pad, p.Id, Row: i / 2, Column: i % 2));
            i++;
        }
        if (cards.Count == 0)
            cards.Add(new ConsoleCell("pads.none", Z("没有手柄", "No controller"), Z("连接手柄后会出现在这里", "Connect a controller and it appears here"), CellKind.Info));
        bool wired = s.Pads.Any(p => p.WiredClass);
        var dongle = new ConsoleCell("dongle", Z("DS5Dongle / 有线", "DS5Dongle / wired"),
            wired ? Z("已连接：HD 触感与手柄麦克风可用", "Connected: HD haptics and controller mic available") : CapabilityText.Reason(CapabilityReason.NeedsWired, _zh),
            CellKind.Info, Row: 50);
        var status = new List<ConsoleCell>
        {
            new("pause", s.IsActive || !s.ManualPaused ? Z("暂停全部", "Pause all") : Z("恢复", "Resume"), s.StatusText, CellKind.Action, Row: 60),
        };
        bool elevated = ElevationHelper.IsElevated;
        var permissions = new List<ConsoleCell>
        {
            new("priv.state", Z("当前权限：", "Privilege: ") + PrivilegeText.State(elevated, _zh),
                elevated ? Z("可以控制管理员窗口（UAC 提示、部分游戏启动器）", "Can control administrator windows (UAC prompts, some game launchers)")
                         : Z("管理员窗口里光标无法点击；需要时以管理员重启", "The cursor can't click administrator windows; restart as administrator when needed"),
                CellKind.Info, Row: 70, Column: 0),
            new("priv.elevatedStartup", Z("以管理员权限自启", "Elevated Startup"),
                Z("登录时通过任务计划静默以管理员启动（替代普通开机启动）", "Start as administrator at logon via Task Scheduler (replaces normal startup)"),
                CellKind.Toggle, StartupRegistration.CurrentMode() == StartupMode.Elevated, Row: 71, Column: 0),
        };
        var svc = InputServiceInstaller.Status();
        permissions.Add(new("priv.inputService", InputServiceText.MenuLabel(svc.Health, _zh), InputServiceText.Detail(svc.Health, _zh, elevated),
            CellKind.Toggle, svc.State == InputServiceState.Running && !svc.NeedsUpdate && svc.Health != InputServiceHealth.NotResponding, Row: 72, Column: 0));
        if (!elevated)
            permissions.Add(new("priv.relaunch", Z("以管理员重启", "Restart as administrator"), Z("弹出 UAC 确认", "Shows a UAC prompt"), CellKind.Action, Row: 70, Column: 1));
        return new()
        {
            new(Z("手柄（✕ 切换该手柄的鼠标模式）", "Controllers (✕ toggles that controller's mouse mode)"), cards),
            new("", new[] { dongle }),
            new(Z("串流中继", "Stream relay"), RelaySection(s)),
            new(Z("状态", "Status"), status),
            new(Z("权限", "Permissions"), permissions),
        };
    }

    List<ConsoleCell> RelaySection(EngineState s)
    {
        var cfg = s.Config;
        string detail;
        if (!cfg.EdgeRelayEnabled) detail = Z("已关闭", "Off");
        else if (!cfg.EdgeRelay.IsValid) detail = Z("配置不完整（需要在 config.json 中设置密钥）", "Config incomplete (set secret in config.json)");
        else detail = Z("监听端口 ", "Listening on port ") + cfg.EdgeRelayPort;
        var cells = new List<ConsoleCell>
        {
            new("relay.toggle", Z("Edge 按键中继", "Edge button relay"), detail, CellKind.Toggle, cfg.EdgeRelayEnabled, Row: 0, Column: 0),
        };
        if (cfg.EdgeRelayEnabled)
        {
            string maskedSecret;
            if (string.IsNullOrEmpty(cfg.EdgeRelaySecret)) maskedSecret = Z("未设置", "not set");
            else if (cfg.EdgeRelaySecret.Length <= 4) maskedSecret = "••••";
            else maskedSecret = cfg.EdgeRelaySecret[..4] + "••••";
            cells.Add(new("relay.info", Z("端口", "Port") + " " + cfg.EdgeRelayPort + " · " + Z("密钥：", "Secret: ") + maskedSecret,
                Kind: CellKind.Info, Row: 1, Column: 0));
            if (s.RelayLastReceived.Length > 0)
                cells.Add(new("relay.last", Z("上次收到", "Last received"), s.RelayLastReceived, CellKind.Info, Row: 2, Column: 0));
        }
        return cells;
    }

    List<ConsoleSection> Pointer(AppConfig cfg)
    {
        var speeds = StickMath.CursorSpeedPresets.Select((v, i) => new ConsoleCell(
            "speed." + v.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Math.Abs(v - 1.0) < 0.001 ? Z("1.0× Mac 基准", "1.0× Mac baseline") : v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "×",
            Kind: CellKind.Chip, On: Math.Abs(cfg.CursorSpeedMultiplier - v) < 0.001, Row: 0, Column: i)).ToList();
        var presets = Enum.GetValues<TouchpadSensitivityPreset>().Select((p, i) => new ConsoleCell("tp." + p, TouchpadMath.MenuTitle(p),
            Kind: CellKind.Chip, On: p == cfg.Preset, Row: 1, Column: i)).ToList();
        var adv = new List<ConsoleCell>
        {
            new("curve", Z("响应曲线：", "Response curve: ") + StickMath.ResponseCurveLabel(cfg.ResponseCurve), Z("与 Mac 一致 · 已锁定", "Same as Mac · locked"), CellKind.Info, Row: 2, Column: 0),
            new("inject", Z("光标定位：", "Cursor positioning: ") + (cfg.CursorInjection == "relative" ? Z("相对", "relative") : Z("绝对（与 Mac 一致）", "absolute (like Mac)")),
                Z("速度按屏幕宽度换算，不受 Windows 缩放和指针设置影响", "Speed follows screen width; Windows scaling and pointer settings do not change it"), CellKind.Info, Row: 2, Column: 1),
        };
        return new()
        {
            new(Z("光标速度", "Cursor speed"), speeds, SectionStyle.Chips),
            new(Z("触控板灵敏度", "Touchpad sensitivity"), presets, SectionStyle.Chips),
            new(Z("高级", "Advanced"), adv),
        };
    }

    List<ConsoleSection> Voice(EngineState s)
    {
        var cfg = s.Config;
        (string Id, string Zh, string En)[] triggers =
        {
            ("mic_or_create_long", "麦克风键 + Create 按住 2 秒", "Mic button + hold Create 2 s"),
            ("mic", "仅麦克风键", "Mic button only"),
            ("create_long", "仅 Create 按住 2 秒", "Hold Create 2 s only"),
        };
        var chips = triggers.Select((t, i) => new ConsoleCell("voice." + t.Id, Z(t.Zh, t.En), Kind: CellKind.Chip, On: cfg.VoiceTypingTrigger == t.Id, Row: 0, Column: i)).ToList();
        var info = new ConsoleCell("voice.how", Z("Win + H 语音输入", "Win + H Voice Typing"),
            Z("左背键 / 麦克风键：按住说话，短按开关", "Left paddle / Mic: hold to talk, tap to toggle"), CellKind.Info, Row: 1);
        bool mic = s.Pads.Any(p => p.ControllerMic);
        var micCell = new ConsoleCell("mic.settings", Z("手柄麦克风", "Controller microphone"),
            Z("语音输入使用系统默认麦克风：在「声音」设置里选择手柄（本工具不修改默认设备）", "Voice Typing uses the default mic: choose the controller in Sound settings (the default is never changed here)"),
            CellKind.Action, Available: mic, Reason: CapabilityText.Reason(CapabilityReason.NeedsWired, _zh), Row: 2);
        return new() { new(Z("触发方式", "Triggers"), chips, SectionStyle.Chips), new("", new[] { info }), new("", new[] { micCell }) };
    }

    List<ConsoleSection> Launch(EngineState s)
    {
        var pos = new Dictionary<string, (int R, int C)> { ["up"] = (0, 1), ["left"] = (1, 0), ["right"] = (1, 2), ["down"] = (2, 1) };
        var slots = FnShortcuts.Slots.Select(slot => new ConsoleCell("slot." + slot, FnShortcuts.MenuLabel(slot),
            FnShortcuts.DisplayName(s.Config.FnShortcuts.TryGetValue(slot, out var path) ? path : null), CellKind.Slot,
            Row: pos[slot].R, Column: pos[slot].C)).ToList();
        var sections = new List<ConsoleSection> { new(Z("Fn + 方向键（✕ 选择应用）", "Fn + D-pad (✕ picks an app)"), slots, SectionStyle.Cross) };
        var mousePads = s.Pads.Where(p => p.MouseMode && p.Id.Length > 0).ToList();
        if (mousePads.Count > 0 && !mousePads.Any(p => p.EdgeExtras))
            sections.Add(new("", new[] { new ConsoleCell("fn.note", Z("Fn 键当前不可用", "Fn is not available right now"), mousePads[0].EdgeReason, CellKind.Info, Row: 10) }));
        return sections;
    }

    List<ConsoleSection> Picker()
    {
        var cells = new List<ConsoleCell>
        {
            new("pick.clear", Z("清空此槽位", "Clear this slot"), Row: 0, Column: 0),
            new("pick.browse", Z("浏览…", "Browse…"), Row: 0, Column: 1),
        };
        for (int i = 0; i < _pickerApps.Count; i++)
            cells.Add(new ConsoleCell("pick." + _pickerApps[i].Path, _pickerApps[i].Name, Row: 1 + i / 2, Column: i % 2));
        return new() { new("", cells) };
    }

    List<ConsoleSection> Feedback(EngineState s)
    {
        var cfg = s.Config;
        var toggles = new List<ConsoleCell>
        {
            new("fb.haptics", Z("触感", "Haptics"), Kind: CellKind.Toggle, On: cfg.Haptics, Row: 0, Column: 0),
            new("fb.sounds", Z("声音", "Sounds"), Kind: CellKind.Toggle, On: cfg.UiSounds, Row: 0, Column: 1),
            new("fb.hud", "HUD", Z("屏幕上方的状态提示", "Status pill on screen"), CellKind.Toggle, cfg.HudEnabled, Row: 1, Column: 0),
        };
        var hdPads = s.Pads.Where(p => p.HdHaptics).Select(p => p.Name).ToList();
        var hd = new List<ConsoleCell>
        {
            new("fb.hd", Z("HD 触感（四声道音频）", "HD haptics (4-channel audio)"), hdPads.Count > 0 ? Z("已启用：", "Active: ") + string.Join(", ", hdPads) : "",
                CellKind.Info, Available: hdPads.Count > 0, Reason: CapabilityText.Reason(CapabilityReason.NeedsWired, _zh), Row: 2, Column: 0),
            new("fb.test", Z("试一下", "Try it"), Row: 2, Column: 1),
        };
        return new() { new(Z("反馈", "Feedback"), toggles), new("", hd) };
    }

    List<ConsoleSection> Help(AppConfig cfg)
    {
        (string Which, string Zh, string En, string Value)[] binds =
        {
            ("leftPaddle", "左背键", "Left paddle", cfg.EdgeLeftPaddle), ("rightPaddle", "右背键", "Right paddle", cfg.EdgeRightPaddle),
            ("fnL", "FnL 单按", "FnL press", cfg.EdgeFnL), ("fnR", "FnR 单按", "FnR press", cfg.EdgeFnR),
            ("l3", "L3（键盘关闭时）", "L3 (keyboard closed)", cfg.L3), ("r3", "R3（键盘关闭时）", "R3 (keyboard closed)", cfg.R3),
        };
        var bindCells = binds.Select((b, i) => new ConsoleCell("bind." + b.Which, Z(b.Zh, b.En), PadActions.Label(b.Value) + Z("（✕ 切换）", " (✕ to change)"),
            Row: i / 2, Column: i % 2)).ToList();
        var map = new List<ConsoleCell>
        {
            new("help.map1", Z("Create + Options 0.6 秒", "Create + Options 0.6 s"), Z("打开 / 关闭控制台；暂停在概览第一张卡片和托盘里", "Open / close the console; pause is on the Overview card and in the tray"), CellKind.Info, Row: 10, Column: 0),
            new("help.map2", Z("Options 按住 2 秒 · 右背键按住 0.5 秒", "Options hold 2 s · right paddle hold 0.5 s"), Z("切换此手柄的鼠标模式", "Toggle this controller's mouse mode"), CellKind.Info, Row: 10, Column: 1),
            new("help.map3", Z("Create 短按", "Create tap"), Z("浏览器里关闭标签；其他应用关闭当前窗口（不会关闭桌面）", "Close tab in browsers; close the window in other apps (never the desktop)"), CellKind.Info, Row: 11, Column: 0),
            new("help.map4", Z("Fn + 方向键", "Fn + D-pad"), Z("快捷启动（需要 Edge 的 Fn）", "Quick launch (needs the Edge's Fn)"), CellKind.Info, Row: 11, Column: 1),
        };
        var sys = new List<ConsoleCell>
        {
            new("sys.startup", Z("开机启动", "Start with Windows"), Kind: CellKind.Toggle, On: StartupRegistration.CurrentMode() == StartupMode.Normal, Row: 20, Column: 0),
            new("sys.keyboard", Z("屏幕键盘", "On-screen keyboard"), Row: 20, Column: 1),
            new("sys.config", Z("打开配置文件夹", "Open config folder"), Row: 21, Column: 0),
        };
        return new() { new(Z("可重绑定（全局，仅 1P）", "Bindings (global, 1P only)"), bindCells), new(Z("按键", "Controls"), map), new(Z("系统", "System"), sys) };
    }
}

/// <summary>Obsidian-glass WPF window. 10-foot sizes in DIPs: 40 / 26 / 24 / 20.</summary>
internal sealed class ConsoleWindow : W.Window
{
    const double TitleSize = 40, TabSize = 26, BodySize = 24, CaptionSize = 20;
    static readonly WM.Brush Glass = Frozen(WM.Color.FromArgb(0xF2, 0x12, 0x13, 0x17));
    static readonly WM.Brush Card = Frozen(WM.Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
    static readonly WM.Brush CardFocus = Frozen(WM.Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    static readonly WM.Brush Line = Frozen(WM.Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
    static readonly WM.Brush Accent = Frozen(WM.Color.FromRgb(0x6B, 0xA8, 0xFF));
    static readonly WM.Brush Warn = Frozen(WM.Color.FromRgb(0xFF, 0xB8, 0x61));
    static readonly WM.Brush Text = Frozen(WM.Colors.White);
    static readonly WM.Brush TextDim = Frozen(WM.Color.FromArgb(0xA0, 0xFF, 0xFF, 0xFF));
    static readonly WM.Brush Dark = Frozen(WM.Color.FromRgb(0x10, 0x10, 0x12));

    readonly bool _zh;
    readonly Action<string> _activate;
    readonly Action<ConsoleTab> _selectTab;
    readonly WC.TextBlock _title = new() { FontSize = TitleSize, FontWeight = W.FontWeights.SemiBold, Foreground = Text };
    readonly WC.TextBlock _status = new() { FontSize = CaptionSize, Foreground = TextDim, VerticalAlignment = W.VerticalAlignment.Center };
    readonly WC.StackPanel _tabs = new() { Orientation = WC.Orientation.Horizontal, Margin = new W.Thickness(0, 18, 0, 18) };
    readonly WC.StackPanel _content = new();
    readonly WC.ScrollViewer _scroll;
    readonly WC.TextBlock _message = new() { FontSize = CaptionSize, Foreground = Warn, HorizontalAlignment = W.HorizontalAlignment.Right };
    readonly Dictionary<string, WC.Border> _cells = new();
    string? _focus;

    static WM.Brush Frozen(WM.Color c) { var b = new WM.SolidColorBrush(c); b.Freeze(); return b; }

    public ConsoleWindow(bool zh, Action<string> activate, Action<ConsoleTab> selectTab, Action close)
    {
        _zh = zh;
        _activate = activate;
        _selectTab = selectTab;
        Title = "GamepadMouseBar";
        WindowStyle = W.WindowStyle.None;
        AllowsTransparency = true;
        Background = WM.Brushes.Transparent;
        ResizeMode = W.ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        Width = 1240;
        Height = 800;
        WindowStartupLocation = W.WindowStartupLocation.CenterScreen;
        FontFamily = new WM.FontFamily("Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI");

        var closeButton = new WC.TextBlock { Text = "✕", FontSize = TabSize, Foreground = TextDim, Margin = new W.Thickness(24, 0, 0, 0), Cursor = WI.Cursors.Hand };
        closeButton.MouseLeftButtonUp += (_, _) => close();
        var header = new WC.DockPanel();
        WC.DockPanel.SetDock(closeButton, WC.Dock.Right);
        WC.DockPanel.SetDock(_status, WC.Dock.Right);
        header.Children.Add(closeButton);
        header.Children.Add(_status);
        header.Children.Add(_title);

        _scroll = new WC.ScrollViewer
        {
            VerticalScrollBarVisibility = WC.ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = WC.ScrollBarVisibility.Disabled,
            Content = _content,
        };
        var footer = new WC.DockPanel { Margin = new W.Thickness(0, 16, 0, 0) };
        WC.DockPanel.SetDock(_message, WC.Dock.Right);
        footer.Children.Add(_message);
        footer.Children.Add(new WC.TextBlock
        {
            FontSize = CaptionSize, Foreground = TextDim,
            Text = zh ? "✕ 选择   ○ 返回 / 关闭   L1 / R1 切换分页   右摇杆 滚动   Options 关闭"
                      : "✕ Select   ○ Back / Close   L1 / R1 Tabs   Right stick Scroll   Options Close"
        });

        var root = new WC.DockPanel();
        WC.DockPanel.SetDock(header, WC.Dock.Top);
        WC.DockPanel.SetDock(_tabs, WC.Dock.Top);
        WC.DockPanel.SetDock(footer, WC.Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(_tabs);
        root.Children.Add(footer);
        root.Children.Add(_scroll);

        Content = new WC.Border
        {
            CornerRadius = new W.CornerRadius(30),
            Background = Glass,
            BorderBrush = Line,
            BorderThickness = new W.Thickness(1),
            Padding = new W.Thickness(44, 36, 44, 30),
            Child = root,
        };
        SourceInitialized += (_, _) => MakeNonActivating();
    }

    /// <summary>Never take focus from the game / app in front (clicks still work).</summary>
    void MakeNonActivating()
    {
        const int GWL_EXSTYLE = -20, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080;
        var hwnd = new W.Interop.WindowInteropHelper(this).Handle;
        Native.SetWindowLong(hwnd, GWL_EXSTYLE, Native.GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    public void Render(ConsoleTab tab, IReadOnlyList<ConsoleSection> sections, string? focus, string status, string message, string? pickerTitle)
    {
        _title.Text = pickerTitle ?? "GamepadMouseBar";
        _status.Text = status;
        _message.Text = message;
        _tabs.Children.Clear();
        _tabs.Opacity = pickerTitle == null ? 1 : 0.35;
        _tabs.Children.Add(new WC.TextBlock { Text = "L1", FontSize = CaptionSize, Foreground = TextDim, VerticalAlignment = W.VerticalAlignment.Center, Margin = new W.Thickness(0, 0, 10, 0) });
        foreach (var t in ConsoleTabs.All)
        {
            bool sel = t == tab;
            var pill = new WC.Border
            {
                CornerRadius = new W.CornerRadius(22),
                Background = sel ? Frozen(WM.Color.FromArgb(0xEB, 0xFF, 0xFF, 0xFF)) : Card,
                Padding = new W.Thickness(18, 6, 18, 6),
                Margin = new W.Thickness(0, 0, 10, 0),
                Cursor = WI.Cursors.Hand,
                Child = new WC.TextBlock { Text = ConsoleTabs.Title(t, _zh), FontSize = TabSize, Foreground = sel ? Dark : Text },
            };
            var captured = t;
            pill.MouseLeftButtonUp += (_, _) => _selectTab(captured);
            _tabs.Children.Add(pill);
        }
        _tabs.Children.Add(new WC.TextBlock { Text = "R1", FontSize = CaptionSize, Foreground = TextDim, VerticalAlignment = W.VerticalAlignment.Center });

        _content.Children.Clear();
        _cells.Clear();
        foreach (var section in sections)
        {
            if (section.Title.Length > 0)
                _content.Children.Add(new WC.TextBlock { Text = section.Title, FontSize = CaptionSize, Foreground = TextDim, Margin = new W.Thickness(0, 14, 0, 10) });
            _content.Children.Add(section.Style switch
            {
                SectionStyle.Chips => ChipRow(section.Cells),
                SectionStyle.Cross => CrossGrid(section.Cells),
                _ => CardGrid(section.Cells),
            });
        }
        _focus = null;
        SetFocus(focus, message);
    }

    public void SetFocus(string? id, string message)
    {
        _message.Text = message;
        if (_focus != null && _cells.TryGetValue(_focus, out var old)) ApplyFocusStyle(old, false);
        _focus = id;
        if (id != null && _cells.TryGetValue(id, out var cell))
        {
            ApplyFocusStyle(cell, true);
            cell.BringIntoView();
        }
    }

    static void ApplyFocusStyle(WC.Border b, bool focused)
    {
        bool chipOn = b.Tag is true;
        b.BorderBrush = focused ? Accent : Line;
        b.BorderThickness = new W.Thickness(focused ? 3 : 1);
        if (!chipOn) b.Background = focused ? CardFocus : Card;
        b.RenderTransformOrigin = new W.Point(0.5, 0.5);
        b.RenderTransform = new WM.ScaleTransform(focused ? 1.03 : 1, focused ? 1.03 : 1);
    }

    W.UIElement CardGrid(IReadOnlyList<ConsoleCell> cells)
    {
        var panel = new WC.StackPanel();
        foreach (var row in cells.GroupBy(c => c.Row).OrderBy(g => g.Key))
        {
            var grid = new WC.Grid { Margin = new W.Thickness(0, 0, 0, 14) };
            grid.ColumnDefinitions.Add(new WC.ColumnDefinition());
            grid.ColumnDefinitions.Add(new WC.ColumnDefinition());
            var list = row.OrderBy(c => c.Column).ToList();
            for (int i = 0; i < list.Count; i++)
            {
                var b = Cell(list[i], fill: true);
                b.Margin = new W.Thickness(i == 0 ? 0 : 7, 0, i == 0 && list.Count > 1 ? 7 : 0, 0);
                WC.Grid.SetColumn(b, Math.Min(1, list[i].Column));
                if (list.Count == 1) WC.Grid.SetColumnSpan(b, 2);
                grid.Children.Add(b);
            }
            panel.Children.Add(grid);
        }
        return panel;
    }

    W.UIElement ChipRow(IReadOnlyList<ConsoleCell> cells)
    {
        var wrap = new WC.WrapPanel { Margin = new W.Thickness(0, 0, 0, 6) };
        foreach (var c in cells.OrderBy(c => c.Column))
        {
            var b = Cell(c, fill: false);
            b.Margin = new W.Thickness(0, 0, 12, 12);
            wrap.Children.Add(b);
        }
        return wrap;
    }

    W.UIElement CrossGrid(IReadOnlyList<ConsoleCell> cells)
    {
        var grid = new WC.Grid();
        for (int i = 0; i < 3; i++)
        {
            grid.ColumnDefinitions.Add(new WC.ColumnDefinition());
            grid.RowDefinitions.Add(new WC.RowDefinition { Height = W.GridLength.Auto });
        }
        foreach (var c in cells)
        {
            var b = Cell(c, fill: true);
            b.Margin = new W.Thickness(7);
            WC.Grid.SetRow(b, Math.Clamp(c.Row, 0, 2));
            WC.Grid.SetColumn(b, Math.Clamp(c.Column, 0, 2));
            grid.Children.Add(b);
        }
        return grid;
    }

    WC.Border Cell(ConsoleCell c, bool fill)
    {
        bool chip = c.Kind == CellKind.Chip;
        bool chipOn = chip && c.On;
        var stack = new WC.StackPanel();
        stack.Children.Add(new WC.TextBlock { Text = c.Title, FontSize = BodySize, Foreground = chipOn ? Dark : Text, TextWrapping = W.TextWrapping.Wrap });
        if (c.Detail.Length > 0)
            stack.Children.Add(new WC.TextBlock { Text = c.Detail, FontSize = CaptionSize, Foreground = TextDim, TextWrapping = W.TextWrapping.Wrap, Margin = new W.Thickness(0, 6, 0, 0) });
        if (!c.Available && c.Reason.Length > 0)
            stack.Children.Add(new WC.TextBlock { Text = c.Reason, FontSize = CaptionSize, Foreground = Warn, TextWrapping = W.TextWrapping.Wrap, Margin = new W.Thickness(0, 6, 0, 0) });

        W.UIElement body = stack;
        if (c.Kind == CellKind.Toggle)
        {
            var dock = new WC.DockPanel();
            var track = new WC.Border
            {
                Width = 64, Height = 36, CornerRadius = new W.CornerRadius(18),
                Background = c.On ? Accent : Frozen(WM.Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)),
                VerticalAlignment = W.VerticalAlignment.Center, Margin = new W.Thickness(16, 0, 0, 0),
                Child = new WC.Border
                {
                    Width = 30, Height = 30, CornerRadius = new W.CornerRadius(15), Background = Text,
                    HorizontalAlignment = c.On ? W.HorizontalAlignment.Right : W.HorizontalAlignment.Left, Margin = new W.Thickness(3),
                },
            };
            WC.DockPanel.SetDock(track, WC.Dock.Right);
            dock.Children.Add(track);
            dock.Children.Add(stack);
            body = dock;
        }

        var border = new WC.Border
        {
            CornerRadius = new W.CornerRadius(18),
            Background = chipOn ? Frozen(WM.Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF)) : Card,
            BorderBrush = Line,
            BorderThickness = new W.Thickness(1),
            Padding = chip ? new W.Thickness(20, 10, 20, 10) : new W.Thickness(24, 18, 24, 18),
            HorizontalAlignment = fill ? W.HorizontalAlignment.Stretch : W.HorizontalAlignment.Left,
            Opacity = c.Available ? 1 : 0.6,
            Cursor = c.Kind == CellKind.Info ? WI.Cursors.Arrow : WI.Cursors.Hand,
            Tag = chipOn,
            Child = body,
        };
        string id = c.Id;
        border.MouseLeftButtonUp += (_, _) => _activate(id);
        _cells[id] = border;
        return border;
    }
}

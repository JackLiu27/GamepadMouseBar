using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

/// <summary>
/// Threading model: the cursor thread ("GMB-Cursor", 1000 Hz) owns every engine field. The UI
/// thread never mutates engine state: it posts commands (<see cref="CommandQueue"/>, applied at
/// the start of each tick) and reads the immutable <see cref="State"/> snapshot. The on-screen
/// keyboard form and its navigation gates belong to the UI thread; the engine hands it pad
/// snapshots and gets "shown" / "hidden" commands back. Slow work (key sequences with sleeps,
/// app launch, config writes) runs on <see cref="ActionWorker"/> threads.
/// </summary>
internal sealed class Engine : IDisposable
{
    AppConfig Config { get; }
    public string ConfigPath { get; }
    FeedbackSounds Sounds { get; } = new();
    DualSenseHidReader Hid { get; } = new();
    TouchpadEngine Touchpad { get; } = new();
    PauseMonitor Pause { get; } = new();
    // UI thread only.
    KeyboardForm? Keyboard { get; set; }
    ToastForm? Toast { get; set; }

    bool ManualPaused { get; set; }
    bool GloballyPaused => ManualPaused || Pause.AutoReason != null;
    bool IsActive => _mouseModes.AnyActive(GloballyPaused);
    string ComputeStatusText()
    {
        if (_mouseModes.AnyOverride) return "Active (Options override)";
        if (ManualPaused) return "Paused manually";
        if (Pause.AutoReason is string reason) return "Auto-paused: " + reason;
        if (_mouseModes.Connected.Count > 0 && !_mouseModes.AnyEnabled) return "Gamepad mode";
        return _mouseModes.Connected.Count > 0 ? "Active" : "No controller";
    }
    string ConnectedControllers { get; set; } = "None";

    /// <summary>Read-only snapshot for the UI thread.</summary>
    public EngineState State => _state;
    public event Action? StateChanged;

    readonly Control _ui;
    Thread? _thread;
    volatile bool _running;
    volatile EngineState _state;
    int _configRevision, _publishedConfigRevision = -1;
    readonly CommandQueue _commands = new();
    // Key sequences (they sleep between events) and slow actions never run on the cursor thread.
    readonly ActionWorker _keys = new("GMB-Keys");
    readonly ActionWorker _actions = new("GMB-Actions");
    readonly FullscreenToggler _fullscreen;
    readonly XInputMirrorFilter _mirrors = new();
    readonly FnGuards _fnGuards = new();
    readonly List<PadSnapshot> _hidPads = new();
    readonly Dictionary<string, uint> _padMasks = new(StringComparer.Ordinal);
    readonly List<SeatPad> _seatPads = new();
    // The pad whose button / touch went down most recently: haptic feedback goes there.
    string _feedbackPad = "";
    bool _fnAnyComboUsed;
    // Layers 2-3: identity / dedup / capabilities per pad (PadModel.cs). Cursor thread only.
    readonly IdentityResolver _identities = new();
    readonly ControllerAudioWindows _audio = new();
    readonly Dictionary<string, (PadFamily Family, PadTransport Transport, PadObservations Observed)> _capsInputs = new(StringComparer.Ordinal);
    readonly Dictionary<string, PadCapabilities> _caps = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _identityKeys = new(StringComparer.Ordinal);
    readonly Dictionary<string, string?> _identityMacs = new(StringComparer.Ordinal);
    readonly HashSet<string> _shadows = new(StringComparer.Ordinal);
    readonly List<string> _wiredPads = new();
    int _padsRevision, _publishedPadsRevision = -1, _seatSignature;
    // Latest merged pad, cloned for the UI thread (on-screen keyboard navigation).
    volatile PadSnapshot _uiPad = new();
    PadSnapshot _pad = new();
    EdgeRelayReceiver? _relay;
    // Edge Relay v2 (Core/EdgeRelayV2.cs): emergency remote mouse gate (cursor thread) and the health
    // snapshot that pc_status replies read (published by the cursor thread, read by the receive thread).
    readonly EmergencyInputGate _emergency = new();
    sealed record RelayHealthSnapshot(int Controllers, bool MouseMode, string? RemoteSender);
    volatile RelayHealthSnapshot _relayHealth = new(0, false, null);
    readonly RateLimiter _remoteRejectLog = new(10);
    readonly ControllerMouseModes _mouseModes = new();
    readonly TouchOwner _touchOwner = new();
    readonly OptionsGesture _optionsGesture = new();
    readonly List<PadSnapshot> _pads = new();
    readonly List<PadSnapshot> _xinputPads = new();
    readonly List<HidTouchEvent> _touchEvents = new();
    // Right Back Paddle bound to a mode toggle: hold 0.5 s (PaddleHold.ModeToggleSeconds), fires once.
    readonly HoldGesture _rightPaddleHold = new();

    double _fx, _fy, _deltaAccX, _deltaAccY, _scrollAccX, _scrollAccY;
    double _smoothLX, _smoothLY;
    // Unlike cursor moves, every wheel message reaches the app, so they are sent at a lower rate.
    const double WheelInterval = 1.0 / 240;
    double _wheelAt;
    bool _leftDown, _rightDown;
    Point? _virtualCursor;

    bool _yWasDown, _squareWasDown;
    double _lastKeyboardToggle = -10, _backLastFire = -10;
    const double KeyboardDebounce = 0.35, BackDebounce = 0.2;

    RepeatGate _dpadUp, _dpadDown, _dpadLeft, _dpadRight;
    enum DpadMode { Normal, Switcher, FullscreenVideo }
    DpadMode _lastDpadMode;
    bool _dpadNeedsRepress;
    // Edge Relay fn_slot vs. the stream's raw D-pad (RelayDpadGuard.cs). Cursor thread only.
    readonly RelayDpadGuard _relayDpad = new();
    readonly bool[] _dpadEff = new bool[RelayDpadGuard.Directions];
    bool _dpadDeferPads;

    bool _switcherOpen, _altHeld, _switcherCrossWas, _switcherCircleWas, _switcherGuard;

    bool _l1Was, _r1Was, _l1Canceled, _r1Canceled;
    double? _l1DownAt, _r1DownAt;
    double _l1LastFire = -10, _r1LastFire = -10;
    const double ShoulderTapMax = 0.45, ShoulderDebounce = 0.2;

    bool _l2Engaged, _r2Engaged;
    double _l2Last = -10, _r2Last = -10;
    const double TriggerEngage = 0.55, TriggerRelease = 0.25;

    bool _createWas, _createLongFired, _createCanceled, _muteWas;
    double? _createDownAt;
    double _optionsLast = -10;
    const double OptionsDebounce = 0.4;
    double CreateVoiceHoldSeconds => Math.Max(0.6, Config.CreateLongPressMs / 1000.0);
    readonly GameExitOverrideTracker _gameExit = new();
    // UAC secure desktop / lock screen is the input desktop (PauseMonitor). Cursor thread.
    bool _secureDesktop;
    double OptionsLongPressSeconds => Math.Max(0.6, Config.OptionsLongPressMs / 1000.0);

    // Control Console (engine side): open flag set by the UI, gesture and navigation state.
    bool _consoleOpen;
    readonly ConsoleGesture _consoleGesture = new();
    readonly Dictionary<string, uint> _consolePrev = new(StringComparer.Ordinal);
    readonly Dictionary<string, RepeatGate[]> _consoleGates = new(StringComparer.Ordinal);
    readonly Dictionary<string, (int, int, int)> _consoleStick = new(StringComparer.Ordinal);

    bool _fnLWas, _fnRWas, _lpWas, _rpWas, _l3Was, _r3Was;
    bool _fnComboUsed;
    bool _fnSuppress;
    readonly bool[] _fnSlotWas = new bool[4];
    double _extraLast = -10;

    // On-screen keyboard navigation: UI thread only.
    RepeatGate[] _kbDir = { new(), new(), new(), new() };
    int _kbStickH, _kbStickV;
    RepeatGate _kbDelete, _kbSpace;
    bool _kbPrevCross, _kbPrevCircle, _kbPrevL1, _kbPrevL2, _kbPrevR2, _kbPrevOptions, _kbPrevR3;
    bool _kbMouseGuard;
    double _kbMouseGuardUntil;
    // Engine thread: the keyboard is open (set by the UI's "shown" / "hidden" commands).
    bool _keyboardOpen;
    double _kbNavAt;
    const double KeyboardNavInterval = 1.0 / 120;

    string _lastStatus = "";

    public Engine(Control ui, AppConfig config, string configPath)
    {
        _ui = ui;
        Config = config;
        ConfigPath = configPath;
        _fullscreen = new FullscreenToggler(new WinFullscreenHost(), Pause.SelfFullscreen);
        InputInjector.ElevatedWindowBlocked += OnElevatedWindowBlocked;
        Sounds.Enabled = config.UiSounds;
        Hid.HapticsAllowed = config.Haptics;
        Touchpad.Preset = config.Preset;
        Touchpad.OnBrowserBack = () => SendBrowserBack("touchpad");
        Touchpad.OnBrowserForward = () => SendBrowserForward("touchpad");
        Touchpad.OnResetVirtualCursor = () => { _virtualCursor = null; _fx = _fy = 0; };
        _state = EngineState.Initial(config);
    }

    public void Start()
    {
        Native.timeBeginPeriod(1);
        Pause.Start(Config);
        Hid.Start();
        XInputReader.StartProbing();
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "GMB-Cursor", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        StartEdgeRelay();
        Logger.Write($"loop started: {StickMath.CursorTickHz:F0}Hz, cursor={Config.CursorInjection}, dpiAwareness={DisplayMetrics.ThreadDpiAwareness()} (2 = per-monitor)");
    }

    // ---- Commands from the UI thread: queued, applied on the cursor thread at the next tick ----

    public void ToggleManualPause() => _commands.Post(ToggleManualPauseCore);
    public void SetPreset(TouchpadSensitivityPreset preset) => _commands.Post(() => SetPresetCore(preset));
    public void SetUiSounds(bool on) => _commands.Post(() => SetUiSoundsCore(on));
    public void SetHaptics(bool on) => _commands.Post(() => SetHapticsCore(on));
    public void SetCursorSpeedMultiplier(double multiplier) => _commands.Post(() => SetCursorSpeedCore(multiplier));
    public void SetResponseCurve(string curve) => _commands.Post(() => SetResponseCurveCore(curve));
    public void SetBinding(string which, string action) => _commands.Post(() => SetBindingCore(which, action));
    public void SetFnShortcut(string slot, string? path) => _commands.Post(() => SetFnShortcutCore(slot, path));
    public void SetStartupMode(StartupMode mode) => _commands.Post(() =>
    {
        Config.StartWithWindows = mode == StartupMode.Normal;
        Config.ElevatedStartup = mode == StartupMode.Elevated;
        SaveConfig();
    });

    /// <summary>Serialize on the cursor thread, write atomically on the action worker.</summary>
    void SaveConfig()
    {
        string json = Config.ToJson();
        string path = ConfigPath;
        _configRevision++;
        _actions.Post("save config", () => AppConfig.WriteAtomic(path, json));
        RaiseState();
    }

    void StartEdgeRelay()
    {
        if (_relayVoiceWas)
            HandleVoiceHybrid(false, ref _relayVoiceWas, ref _relayVoicePttStarted, ref _relayVoicePttDownAt, "relay-stop", Native.NowSeconds());
        // Restart (cursor thread, SetEdgeRelay): nothing injected by the old session stays down.
        if (_relay != null) ApplyRemote(_emergency.ReleaseAndEnd(), "relay restart");
        _relay?.Dispose();
        _relay = null;
        var cfg = Config.EdgeRelay;
        if (cfg.Enabled && string.IsNullOrWhiteSpace(cfg.Secret))
        {
            Logger.Write("edgeRelay: enabled but secret is empty — not starting receiver");
            return;
        }
        if (!cfg.IsValid) return;
        _relay = new EdgeRelayReceiver(cfg.Port, cfg.Secret, packet =>
        {
            _commands.Post(() => DispatchRelayEvent(packet));
        }, skew =>
        {
            if (Config.HudEnabled) ShowNotice(EdgeRelayDropDiagnostics.SkewNotice(skew, Zh));
        }, RelayHealthForReply);
        _relay.Start();
    }

    /// <summary>
    /// Receive thread, once per ping (≤ every 2 s per Mac): what pc_status reports. Controllers and
    /// Mouse Mode come from the cursor thread's snapshot; the service state from the cached SCM /
    /// health monitor status (never on the cursor thread). Never throws.
    /// </summary>
    (PcHealth Health, string? RemoteSender) RelayHealthForReply()
    {
        var snap = _relayHealth;
        InputServiceHealth service;
        try { service = InputServiceInstaller.Status().Health; }
        catch { service = InputServiceHealth.Unknown; }
        int hidError = 0;
        try { hidError = Hid.LastOpenError; } catch { }
        return (new PcHealth(snap.Controllers, snap.MouseMode, service, AppBuild.InformationalVersion, hidError), snap.RemoteSender);
    }

    /// <summary>Cursor thread, every tick right after ReadPads: emergency timeouts / controller
    /// return, and the health snapshot for pc_status (a new object only when something changed).</summary>
    void TickEmergency(double now)
    {
        int controllers = _pads.Count;
        ApplyRemote(_emergency.Tick(controllers, now), "tick");
        bool mouse = IsActive;
        string? sender = _emergency.SessionActive(now) ? _emergency.Sender : null;
        var h = _relayHealth;
        if (h.Controllers != controllers || h.MouseMode != mouse || h.RemoteSender != sender)
            _relayHealth = new RelayHealthSnapshot(controllers, mouse, sender);
    }

    /// <summary>
    /// Cursor thread: emergency remote mouse packets from the Mac (already HMAC / replay / rate
    /// checked by the receiver). The gate accepts them only with an enabled session from that Mac AND
    /// no controller on this PC. Injection goes through InputInjector, so the SYSTEM input service
    /// covers the UAC secure desktop; relative moves are used whatever the cursor injection setting.
    /// </summary>
    void HandleRemotePacket(EdgeRelayPacket packet)
    {
        double now = Native.NowSeconds();
        int controllers = _pads.Count;
        if (packet.Type == EdgeRelayPacketType.RemoteMode)
        {
            ApplyRemote(_emergency.OnMode(packet.Sender, packet.Enabled == true, controllers, now), "remote_mode");
            return;
        }
        var a = new RemoteActions();
        var verdict = _emergency.OnInput(packet, controllers, now, a);
        ApplyRemote(a, EdgeRelayCodec.TypeToString(packet.Type));
        if (verdict != RemoteVerdict.Accept && _remoteRejectLog.TryAcquire(now, out int suppressed))
            Logger.Write("edgeRelay: rejected " + EdgeRelayCodec.TypeToString(packet.Type)
                + (packet.Type == EdgeRelayPacketType.RemoteKey ? " key=" + (packet.Key ?? "?") : "")
                + " from " + (packet.Sender ?? "unknown") + ": " + verdict
                + (controllers > 0 ? " (" + controllers + " controller(s) present)" : "")
                + (suppressed > 0 ? " (+" + suppressed + " not logged)" : ""));
    }

    /// <summary>Cursor thread. Releases first, then motion / wheel; key chords on the key worker.</summary>
    void ApplyRemote(RemoteActions a, string source)
    {
        if (a.Log != null) Logger.Write("edgeRelay: " + a.Log);
        if (a.Refused && _remoteRejectLog.TryAcquire(Native.NowSeconds()))
            Logger.Write("edgeRelay: emergency remote mouse refused (" + source + "): this PC has a controller");
        if (a.Started) ShowNotice(Zh ? "应急遥控鼠标：已由 Mac 开启" : "Emergency remote mouse: ON (from the Mac)");
        if (a.Ended) ShowNotice(Zh ? "应急遥控鼠标：已关闭" : "Emergency remote mouse: OFF");
        if (a.IsEmpty) return;
        try
        {
            foreach (var (button, down) in a.Buttons)
            {
                switch (button)
                {
                    case RemoteButton.Left: if (down) InputInjector.LeftDown(); else InputInjector.LeftUp(); break;
                    case RemoteButton.Right: if (down) InputInjector.RightDown(); else InputInjector.RightUp(); break;
                    default: if (down) InputInjector.MiddleDown(); else InputInjector.MiddleUp(); break;
                }
            }
            if (a.MoveDx != 0 || a.MoveDy != 0) InputInjector.MouseMoveRelative(a.MoveDx, a.MoveDy);
            if (a.WheelDx != 0 || a.WheelDy != 0) InputInjector.Wheel(a.WheelDy, a.WheelDx);
            if (a.KeyChord is ushort[] chord)
            {
                Logger.Write("edgeRelay: remote_key " + string.Join("+", chord.Select(k => "0x" + k.ToString("X2"))));
                _keys.Post("relay remote_key", () => InputInjector.Chord(chord));
            }
        }
        catch (Exception ex)
        {
            Logger.Write("edgeRelay: remote input failed (" + source + "): " + ex.Message);
        }
    }

    void DispatchRelayEvent(EdgeRelayPacket packet)
    {
        var slot = packet.Slot;
        switch (packet.Type)
        {
            case EdgeRelayPacketType.RemoteMode:
            case EdgeRelayPacketType.RemoteMove:
            case EdgeRelayPacketType.RemoteClick:
            case EdgeRelayPacketType.RemoteScroll:
            case EdgeRelayPacketType.RemoteKey:
                HandleRemotePacket(packet);
                break;
            case EdgeRelayPacketType.TypeText:
                TypeRelayText(packet.Text ?? "", packet.MsgId ?? "?");
                break;
            case EdgeRelayPacketType.VoiceStatus:
                ShowVoiceRelayStatus(packet);
                break;
            case EdgeRelayPacketType.VoiceDown:
                HandleVoiceHybrid(true, ref _relayVoiceWas, ref _relayVoicePttStarted, ref _relayVoicePttDownAt, "relay", Native.NowSeconds());
                break;
            case EdgeRelayPacketType.VoiceUp:
                HandleVoiceHybrid(false, ref _relayVoiceWas, ref _relayVoicePttStarted, ref _relayVoicePttDownAt, "relay", Native.NowSeconds());
                break;
            case EdgeRelayPacketType.ToggleMode:
                // The Mac already timed the 0.5 s Right Back Paddle hold: run it now, no second delay.
                var primaryId = _mouseModes.PrimaryId;
                if (primaryId != null) ToggleControllerMouseMode(primaryId, "relay");
                else if (_seatPads.Count > 0) ToggleControllerMouseMode(_seatPads[0].Id, "relay");
                break;
            case EdgeRelayPacketType.FnSlot:
            {
                // The stream also delivered (or is about to deliver) the raw D-pad press of this
                // combo to the virtual pad: keep it from running its volume / page / arrow action.
                int caught = _relayDpad.NoteFnSlot(Native.NowSeconds());
                Logger.Write("edgeRelay: fn_slot " + (slot ?? "?") + ", D-pad actions suppressed for "
                    + (RelayDpadGuard.SuppressSeconds * 1000).ToString("0") + " ms"
                    + (caught > 0 ? " (caught " + caught + " pending/held direction" + (caught == 1 ? ")" : "s)") : ""));
                if (slot != null) LaunchFnSlot(slot);
                break;
            }
        }
    }

    /// <summary>
    /// Mac speech relay: type text recognized on the Mac at the PC caret. Runs on the key worker
    /// (FIFO), so chunks are typed in arrival order and never interleave with shortcut chords. Not
    /// gated on Mouse Mode: the user dictates on purpose, also in Gamepad Mode (game chat).
    /// </summary>
    readonly VoicePreviewTracker _voicePreview = new();
    // Remote dictation haptics (Core/RemoteVoiceHaptics.cs): start / done / error taps, one per
    // session and state. Cursor thread.
    readonly RemoteVoiceHaptics _voiceHaptics = new();
    readonly HapticPulseSchedule _voicePulses = new();

    void TypeRelayText(string text, string msgId)
    {
        _keys.Post("relay type_text", () =>
        {
            bool ok = InputInjector.TypeUnicodeText(text);
            Logger.Write("edgeRelay: type_text " + msgId + (ok ? " typed" : " FAILED") + " (" + text.Length + " chars)");
        });
    }

    /// <summary>
    /// Mac speech relay HUD: listening (persistent, 35 s safety, renewed by every update and by the
    /// Mac's listening keepalive every 5 s, so it lasts the whole session) / live caption while speaking
    /// (partial) / processing / done / error. Cursor thread (commands), so packets are applied in
    /// arrival order; the tracker drops late / older-session updates.
    /// </summary>
    void ShowVoiceRelayStatus(EdgeRelayPacket packet)
    {
        // Haptics first and independent of the HUD setting (the HUD may be off, the hands still feel it).
        PlayRemoteVoiceCue(packet);
        var spec = _voicePreview.OnStatus(packet.Sender, packet.State, packet.Session, packet.Preview, packet.Reason);
        if (spec == null || !Config.HudEnabled) return;
        var s = spec.Value;
        Ui(() =>
        {
            Toast ??= new ToastForm();
            Toast.ShowVoiceStatus(s);
        });
    }

    /// <summary>
    /// Remote dictation: the Mac does not touch the controller while a stream is in front, so the PC
    /// gives the start / done / error taps, with the same intents as local dictation (VoiceOn /
    /// VoiceOff), through Feedback() (HD audio haptics when ready, else rumble; Config.Haptics
    /// respected there). RemoteVoiceHaptics deduplicates per (sender, session, state): never on
    /// partial / processing, keepalive / duplicate packets or late packets of an older session.
    /// </summary>
    void PlayRemoteVoiceCue(EdgeRelayPacket packet)
    {
        var cue = _voiceHaptics.OnStatus(packet.Sender, packet.State, packet.Session);
        if (cue == RemoteVoiceCue.None) return;
        var targets = VoiceFeedbackTargets();
        Logger.Write("edgeRelay: remote voice haptic " + cue.ToString().ToLowerInvariant()
            + (packet.Session is int sid ? " session=" + sid : "")
            + (Config.Haptics ? " -> " + targets.Length + " pad(s)" : " (haptics off)"));
        foreach (var intent in _voicePulses.Start(VoiceHapticPatterns.For(cue), Native.NowSeconds()))
            Feedback(intent, targets);
    }

    /// <summary>
    /// Remote dictation is started on purpose from the controller, in Mouse Mode or in Gamepad Mode
    /// (game chat): the mouse pads as usual, else every connected pad (no duplicate transport shadows),
    /// so the taps are never lost just because no pad drives the mouse.
    /// </summary>
    string[] VoiceFeedbackTargets()
    {
        var targets = FeedbackTargets();
        if (targets.Length > 0) return targets;
        return _pads.Where(p => p.Connected && !_shadows.Contains(p.Id)).Select(p => p.Id).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Cursor tick: the later pulses of a voice haptic pattern (the error double settle).</summary>
    void TickVoicePulses(double now)
    {
        if (_voicePulses.PendingCount == 0) return;
        var due = _voicePulses.Due(now);
        if (due.Count == 0) return;
        var targets = VoiceFeedbackTargets();
        foreach (var intent in due) Feedback(intent, targets);
    }

    void ToggleManualPauseCore()
    {
        if (IsActive)
        {
            ManualPaused = true;
            _mouseModes.ClearOverrides();
            EnterPaused("manual");
        }
        else
        {
            ManualPaused = false;
            _mouseModes.Resume(stillPaused: Pause.AutoReason != null);
            Sounds.Play(FeedbackKind.ModeChange);
        }
        Logger.Write("manual paused=" + ManualPaused + " override=" + _mouseModes.AnyOverride);
        RaiseState();
    }

    void SetPresetCore(TouchpadSensitivityPreset preset)
    {
        Config.TouchpadSensitivity = TouchpadMath.PresetId(preset);
        Touchpad.Preset = preset;
        SaveConfig();
    }

    void SetUiSoundsCore(bool on)
    {
        Config.UiSounds = on;
        Sounds.Enabled = on;
        SaveConfig();
    }

    void SetHapticsCore(bool on)
    {
        Config.Haptics = on;
        Hid.HapticsAllowed = on;
        SaveConfig();
        if (on)
        {
            _audio.RequestRecovery("haptics on");
            NoteHapticsEvent(HapticsAssertReason.Recovery);
        }
    }

    /// <summary>The pad that just pressed something, if it drives the mouse; else every mouse pad.</summary>
    string[] FeedbackTargets()
    {
        var targets = Hid.RumbleTargets;
        if (_feedbackPad.Length > 0 && Array.IndexOf(targets, _feedbackPad) >= 0) return new[] { _feedbackPad };
        return targets;
    }

    void PulseClickHaptic()
    {
        if (!IsActive || !Config.Haptics) return;
        Feedback(FeedbackIntent.Click, FeedbackTargets());
    }

    void SetCursorSpeedCore(double multiplier)
    {
        Config.CursorSpeedMultiplier = multiplier;
        SaveConfig();
        Logger.Write("cursor speed multiplier=" + Config.CursorSpeedMultiplier);
    }

    void SetResponseCurveCore(string curve)
    {
        Config.ResponseCurve = StickMath.NormalizeResponseCurve(curve);
        SaveConfig();
        Logger.Write("response curve=" + Config.ResponseCurve);
    }

    void SetBindingCore(string which, string action)
    {
        action = PadActions.Normalize(action);
        switch (which)
        {
            case "leftPaddle": Config.EdgeLeftPaddle = action; break;
            case "rightPaddle": Config.EdgeRightPaddle = action; break;
            case "fnL": Config.EdgeFnL = action; break;
            case "fnR": Config.EdgeFnR = action; break;
            case "l3": Config.L3 = action; break;
            case "r3": Config.R3 = action; break;
        }
        SaveConfig();
    }

    public void ToggleKeyboardFromMenu() => Ui(() => ToggleKeyboard("menu"));

    void Loop()
    {
        double last = Native.NowSeconds();
        double next = last;
        IntPtr timer = CreateLoopTimer();
        var failures = new TickFailurePolicy();
        try
        {
            while (_running)
            {
                double now = Native.NowSeconds();
                double dt = StickMath.ClampDt(now - last);
                last = now;
                try
                {
                    _commands.Drain(ex => Logger.Write("command failed: " + ex));
                    Tick(now, dt);
                    PublishState();
                    failures.OnSuccess();
                }
                catch (Exception ex)
                {
                    OnTickFailed(failures, ex, now);
                }

                // Motion is integrated over real elapsed time, so a late tick loses no distance.
                double interval = IsActive ? 1.0 / StickMath.CursorTickHz : IdleTickInterval;
                double end = Native.NowSeconds();
                next += interval;
                if (next < end || next > end + interval) next = end + interval;
                WaitHighRes(timer, (next - end) * 1000.0);
            }
        }
        finally
        {
            if (timer != IntPtr.Zero && timer != Native.InvalidHandle)
                Native.CloseHandle(timer);
        }
    }

    const double IdleTickInterval = 1.0 / 250;

    /// <summary>
    /// A tick threw. Logged (rate limited, so a per-tick exception cannot flood the log); when it keeps
    /// failing (~100 ticks / ~1 s, <see cref="TickFailurePolicy"/>) the transient sub-state is reset and
    /// the user is told, and the loop keeps running: Mouse Mode never wedges silently.
    /// </summary>
    void OnTickFailed(TickFailurePolicy failures, Exception ex, double now)
    {
        try
        {
            var a = failures.OnFailure(ex.GetType().FullName + ": " + ex.Message, now);
            if (a.Log) Logger.Write("tick error" + (a.Suppressed > 0 ? " (" + a.Suppressed + " similar suppressed)" : "") + ": " + ex);
            if (!a.Recover) return;
            Logger.Write("tick: failing persistently, resetting transient state (recovery #" + failures.TotalRecoveries + ")");
            ResetTransientState("tick failures");
            if (a.Notify) ShowNotice(TickFailurePolicy.RecoveredText(Zh));
        }
        catch { /* the recovery path itself must never take the loop down */ }
    }

    /// <summary>
    /// Releases everything a half-finished tick may have left behind: held mouse buttons, Alt of the
    /// switcher, modifiers, gestures and motion. Every step on its own, so one failing step cannot
    /// stop the others. Cursor thread.
    /// </summary>
    void ResetTransientState(string reason)
    {
        void Step(string name, Action a)
        {
            try { a(); }
            catch (Exception ex) { Logger.Write("reset (" + reason + "): " + name + " failed: " + ex.Message); }
        }
        Step("buttons", ReleaseButtons);
        // The Mac's remote_mode keepalive (0.5 s) re-opens the session if it is still wanted.
        Step("emergency", () => ApplyRemote(_emergency.ReleaseAndEnd(), "reset"));
        Step("alt", ReleaseAlt);
        Step("switcher", () => _switcherOpen = false);
        Step("modifiers", () => _keys.Post("release modifiers", InputInjector.ReleaseModifiers));
        Step("motion", ResetMotion);
        Step("shoulders", ResetCursorShoulders);
        Step("touchpad", Touchpad.Reset);
        Step("display", DisplayMetrics.Invalidate);
        Step("cursor", () => _cursorEnvironmentChanged = true);
        Step("gestures", () =>
        {
            // Re-arm edge detection from the current pad, so a button held across the reset does
            // not fire again; a later press works normally.
            _createDownAt = null; _createLongFired = false; _createCanceled = true;
            _l1DownAt = _r1DownAt = null; _l1Canceled = _r1Canceled = true;
            _l2Engaged = _r2Engaged = false;
            _dpadNeedsRepress = true;
        });
    }

    static readonly bool Zh = System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    /// <summary>Any thread: a brief amber pill (never activates, never blocks). Shown even with the HUD
    /// off: these are rare answers to something the user did or must know (cf. the elevation notice).</summary>
    public void ShowNotice(string text) => Ui(() =>
    {
        try
        {
            Toast ??= new ToastForm();
            Toast.ShowNotice(text);
        }
        catch (Exception ex) { Logger.Write("notice failed: " + ex.Message); }
    });

    /// <summary>
    /// UI thread (PowerModeChanged Resume). Everything that may not have survived sleep is re-checked
    /// on the cursor thread at the next tick: cursor / display caches, HID rescan (re-probes parked
    /// paths), HD haptics, the Edge Relay socket, the input service status cache. Never throws.
    /// </summary>
    public void OnResumed() => _commands.Post(() =>
    {
        ResetTransientState("resume");
        ResetCursorEnvironment("resume");
        void Step(string name, Action a)
        {
            try { a(); }
            catch (Exception ex) { Logger.Write("resume: " + name + " failed: " + ex.Message); }
        }
        Step("hid rescan", () => Hid.Rescan("resume"));
        Step("haptics", () =>
        {
            _audio.RequestRecovery("resume");
            NoteHapticsEvent(HapticsAssertReason.Recovery, 1.5, 5);
        });
        Step("edge relay", () => _relay?.EnsureBound("resume"));
        Step("input service", () =>
        {
            InputServiceInstaller.InvalidateStatus();
            InputServiceMonitor.Request("resume"); // background Ping + build check
        });
        Logger.Write("resume: health re-check queued (relay " + (_relay == null ? "off" : _relay.IsBound ? "bound" : "not bound") + ")");
    });

    /// <summary>Network address changed (any thread): rebind the relay if it is not bound.</summary>
    public void OnNetworkChanged() => _commands.Post(() =>
    {
        try { _relay?.EnsureBound("network change"); }
        catch (Exception ex) { Logger.Write("network change: relay check failed: " + ex.Message); }
    });

    static IntPtr CreateLoopTimer()
    {
        IntPtr timer = Native.CreateWaitableTimerEx(
            IntPtr.Zero, null,
            Native.CREATE_WAITABLE_TIMER_MANUAL_RESET | Native.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            Native.TIMER_ALL_ACCESS);
        if (timer != IntPtr.Zero && timer != Native.InvalidHandle)
            return timer;
        int highResErr = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        timer = Native.CreateWaitableTimerEx(
            IntPtr.Zero, null,
            Native.CREATE_WAITABLE_TIMER_MANUAL_RESET,
            Native.TIMER_ALL_ACCESS);
        if (timer != IntPtr.Zero && timer != Native.InvalidHandle)
        {
            Logger.Write("loop: high-res timer unavailable err=" + highResErr + ", using standard waitable timer");
            return timer;
        }
        Logger.Write("loop: waitable timer unavailable err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + ", using sleep fallback");
        return IntPtr.Zero;
    }

    static bool _loggedTimerWaitError;

    static void WaitHighRes(IntPtr timer, double remainMs)
    {
        if (timer != IntPtr.Zero && timer != Native.InvalidHandle)
        {
            // Negative due time is relative, in 100 ns units. A positive FILETIME here
            // would park the loop until that absolute timestamp.
            long due = -Math.Max(1, (long)(remainMs * 10000.0));
            if (Native.SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                uint wait = Native.WaitForSingleObject(timer, Native.INFINITE);
                if (wait == 0) return;
                if (!_loggedTimerWaitError)
                {
                    _loggedTimerWaitError = true;
                    Logger.Write("loop: WaitForSingleObject failed wait=" + wait + " err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                }
            }
            else if (!_loggedTimerWaitError)
            {
                _loggedTimerWaitError = true;
                Logger.Write("loop: SetWaitableTimer failed err=" + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            }
        }
        Thread.Sleep(1);
    }

    readonly HashSet<string> _idlePads = new(StringComparer.Ordinal);

    /// <summary>
    /// A HID pad silent for <see cref="PadSource.HidStaleSeconds"/> whose handle is still open is an
    /// idle couch controller (virtual pads only report on change): it keeps its seat, but whatever its
    /// last report held is released, so a frozen snapshot can never drive the PC.
    /// </summary>
    void NeutralizeIdlePads(double now)
    {
        foreach (var p in _hidPads)
        {
            if (HidPadLiveness.Classify(p, now) == HidPadFreshness.IdleConnected)
            {
                bool held = p.HasInput;
                HidPadLiveness.Neutralize(p);
                if (_idlePads.Add(p.Id)) Logger.Write("hid: " + p.Name + " idle for " + (now - p.LastReportAt).ToString("0") + " s with a live handle; keeping its seat" + (held ? ", releasing its frozen input" : ""));
            }
            else _idlePads.Remove(p.Id);
        }
        if (_idlePads.Count > 0) _idlePads.RemoveWhere(id => !_hidPads.Any(p => p.Id == id));
    }

    /// <summary>
    /// HID DualSenses and XInput pads are read side by side (a 2P Xbox pad works next to a 1P
    /// DualSense). XInput copies of a HID pad are dropped by behaviour, and a HID pad that went
    /// silent long ago (frozen snapshot of a dead stream) no longer holds a seat.
    /// </summary>
    void ReadPads(double now)
    {
        _pads.Clear();
        _hidPads.Clear();
        _xinputPads.Clear();
        _touchEvents.Clear();
        Hid.Poll(_hidPads, _touchEvents);
        _hidPads.RemoveAll(p => PadSource.IsStale(p, now));
        NeutralizeIdlePads(now);
        _hidPads.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase));
        XInputReader.ReadAll(_xinputPads, now);
        var xinput = _mirrors.Filter(_hidPads, _xinputPads);
        _pads.AddRange(_hidPads);
        _pads.AddRange(xinput);
        ResolvePadModel(now);

        string names = Hid.ConnectedNames;
        if (xinput.Count > 0)
            names = (names.Length > 0 ? names + ", " : "") + (xinput.Count == 1 ? "XInput" : "XInput x" + xinput.Count);
        ConnectedControllers = names.Length > 0 ? names : "None";

        _fnAnyComboUsed = false;
        _seatPads.Clear();
        foreach (var pad in _pads)
        {
            uint mask = pad.ButtonMask;
            uint previous = _padMasks.GetValueOrDefault(pad.Id);
            if ((mask & ~previous) != 0) _feedbackPad = pad.Id;
            _padMasks[pad.Id] = mask;
            var guard = _fnGuards.For(pad.Id);
            guard.Apply(pad);
            if (guard.ComboUsed) _fnAnyComboUsed = true;
            string key = _identityKeys.TryGetValue(pad.Id, out var k) ? k : pad.Id;
            _seatPads.Add(new SeatPad(pad.Id, key, PadSource.SeatRank(pad), pad.Used));
        }
        var ids = _pads.Select(p => p.Id).ToList();
        _fnGuards.KeepOnly(ids);
        if (_padMasks.Count > ids.Count)
            foreach (var id in _padMasks.Keys.Where(k => !ids.Contains(k)).ToList()) _padMasks.Remove(id);
        _mouseModes.Sync(_seatPads, now);
        int signature = 17;
        foreach (var pad in _pads)
            signature = HashCode.Combine(signature, pad.Id, _mouseModes.IsEnabled(pad.Id), _mouseModes.SeatNumber(pad.Id));
        if (signature != _seatSignature) { _seatSignature = signature; _padsRevision++; }
    }

    static PadFamily FamilyOf(PadSnapshot pad) =>
        pad.IsDualSenseEdge ? PadFamily.DualSenseEdge : pad.IsDualSense ? PadFamily.DualSense
        : pad.Transport == PadTransport.XInput ? PadFamily.Xbox : PadFamily.Other;

    /// <summary>
    /// Transport -> identity (MAC across Bluetooth / USB / DS5Dongle) -> dedup -> capabilities.
    /// A pad that left releases its held state; the same controller on two transports at once is
    /// read only from the better one.
    /// </summary>
    void ResolvePadModel(double now)
    {
        bool anyGone = false;
        foreach (var id in _identityKeys.Keys)
            if (!_pads.Exists(p => p.Id == id)) { anyGone = true; break; }
        if (anyGone)
        {
            var departed = _identityKeys.Keys.Where(id => !_pads.Exists(p => p.Id == id)).ToList();
            foreach (var id in departed)
            {
                _identities.Depart(id, now);
                _identityKeys.Remove(id);
                _identityMacs.Remove(id);
                _capsInputs.Remove(id);
                _caps.Remove(id);
            }
            ReleaseForSourceChange(departed);
            _padsRevision++;
        }

        var sources = new List<SourceDedup.Source>(_pads.Count);
        _wiredPads.Clear();
        foreach (var pad in _pads)
        {
            // Resolve only when the pad is new or its MAC changed (this runs at 1000 Hz).
            if (!_identityKeys.TryGetValue(pad.Id, out var key) || _identityMacs.GetValueOrDefault(pad.Id) != pad.Mac)
            {
                // A controller (re)attached: never keep a cursor / motion state from before.
                if (!_identityKeys.ContainsKey(pad.Id)) { ResetMotion(); _cursorEnvironmentChanged = true; DisplayMetrics.Invalidate(); }
                key = _identities.Resolve(pad.Id, pad.Mac, null, FamilyOf(pad), pad.Transport, pad.Name, now);
                _identityKeys[pad.Id] = key;
                _identityMacs[pad.Id] = pad.Mac;
                _padsRevision++;
            }
            sources.Add(new SourceDedup.Source(pad.Id, key, pad.Transport));
            if (pad.Transport.IsWiredClass()) _wiredPads.Add(pad.Id);
        }
        foreach (var line in _identities.DrainLog()) Logger.Write("identity: " + line);
        if (_pads.Count == 0)
        {
            if (!_hadNoPads) OnAllControllersLeft();
            _hadNoPads = true;
        }
        else if (_hadNoPads)
        {
            _hadNoPads = false;
            OnControllersReturned();
        }

        var active = SourceDedup.Active(sources);
        _shadows.Clear();
        foreach (var s in sources) if (!active.Contains(s.Id)) _shadows.Add(s.Id);
        if (_shadows.Count > 0)
        {
            _pads.RemoveAll(p => _shadows.Contains(p.Id));
            _touchEvents.RemoveAll(e => _shadows.Contains(e.DeviceId));
        }

        _audio.Refresh(_wiredPads, now);
        foreach (var pad in _pads)
        {
            var observed = new PadObservations(pad.SawEdgeBits, pad.SawTouch, _audio.HapticsReady(pad.Id),
                _audio.MicAvailable(pad.Id), false, pad.HidLive);
            var inputs = (FamilyOf(pad), pad.Transport, observed);
            if (_capsInputs.TryGetValue(pad.Id, out var prev) && prev == inputs) continue;
            _capsInputs[pad.Id] = inputs;
            var caps = PadCapabilities.Derive(inputs.Item1, inputs.Item2, observed);
            _caps[pad.Id] = caps;
            _padsRevision++;
            Logger.Write("capabilities " + pad.Id + " [" + _identityKeys.GetValueOrDefault(pad.Id) + "] " + caps.Family + " via " + caps.Transport
                + (pad.TransportConfirmed || pad.Transport == PadTransport.XInput ? "" : " (inferred)") + ": "
                + string.Join("; ", caps.Describe(false).Select(d => (d.Usable ? "+" : "-") + d.Text)));
        }
    }

    /// <summary>A controller left (Bluetooth / USB / DS5Dongle switch, sleep, unplug): release what it held.</summary>
    void ReleaseForSourceChange(List<string> departed)
    {
        ReleaseButtons();
        if ((_lpPttStarted || _micPttStarted) && _voiceTypingActive)
            TriggerVoiceTyping("controller-switch", force: true);
        _lpPttStarted = _micPttStarted = false;
        _lpWas = _muteWas = false;
        _createDownAt = null;
        _createCanceled = true;
        Logger.Write("released held buttons / touch / voice for departed controller(s) " + string.Join(",", departed));
        // A reconnected pad starts fresh: its first HD pulse sends the initial enable report.
        lock (_hapticsGate) foreach (var id in departed) _hapticsKeepers.Remove(id);
    }

    /// <summary>
    /// Layer 5-6: intent -> renderer per pad capability. HD haptics on the pad's own 4-channel audio
    /// endpoint (DS5Dongle / wired), else coalesced HID rumble, else nothing. Cursor thread.
    /// </summary>
    void Feedback(FeedbackIntent intent, string[] targets)
    {
        if (!Config.Haptics || targets.Length == 0) return;
        var rumble = new List<string>(targets.Length);
        foreach (var id in targets)
        {
            _caps.TryGetValue(id, out var caps);
            var renderer = caps == null ? FeedbackRenderer.HidRumble : FeedbackRouting.Renderer(caps, true, _audio.HapticsReady(id));
            if (renderer == FeedbackRenderer.AudioHaptics)
            {
                // Re-assert audio-haptics mode first (throttled by HapticsModeKeeper), then the pulse.
                AssertHapticsMode(id, Native.NowSeconds(), forPulse: true);
                if (_audio.Play(intent, id)) continue;
            }
            if (renderer != FeedbackRenderer.None) rumble.Add(id);
        }
        if (rumble.Count == 0) return;
        var pads = rumble.ToArray();
        switch (intent)
        {
            case FeedbackIntent.MouseOn: Hid.PulseMouseOn(pads); break;
            case FeedbackIntent.GamepadMode: Hid.PulseGamepadMode(pads); break;
            case FeedbackIntent.Thock: Hid.PulseThock(pads); break;
            case FeedbackIntent.VoiceOn: Hid.PulseVoiceOn(pads); break;
            case FeedbackIntent.VoiceOff: Hid.PulseVoiceOff(pads); break;
            case FeedbackIntent.AppLaunch: Hid.PulseAppLaunch(pads); break;
            default: Hid.PulseClick(pads); break;
        }
    }

    // ---- HD haptics: audio-haptics mode re-assertion (policy: Core/HapticsHealth.cs) ----

    readonly object _hapticsGate = new();
    readonly Dictionary<string, HapticsModeKeeper> _hapticsKeepers = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<HapticsAssertReason, HapticsRateGate> _hapticsLogGates = new();
    readonly List<(double At, HapticsAssertReason Reason)> _hapticsReassertAt = new();
    int _seenAudioGeneration;
    string? _lastAutoPause;

    /// <summary>Sends the USB enable report when the pad's keeper says so (events right away, else at most 1/s).</summary>
    void AssertHapticsMode(string id, double now, bool forPulse)
    {
        lock (_hapticsGate)
        {
            int gen = _audio.OpenGeneration;
            if (gen != _seenAudioGeneration)
            {
                _seenAudioGeneration = gen;
                foreach (var keeper in _hapticsKeepers.Values) keeper.Note(HapticsAssertReason.OutputReopened);
            }
            if (!_hapticsKeepers.TryGetValue(id, out var k)) _hapticsKeepers[id] = k = new HapticsModeKeeper();
            if ((forPulse ? k.BeforePulse(now) : k.Standalone(now)) is not HapticsAssertReason reason) return;
            bool ok = Hid.EnableAudioHaptics(id);
            k.Asserted(now, ok);
            if (reason == HapticsAssertReason.Initial)
            {
                Logger.Write("audio: audio-haptics mode enabled on " + id + " ok=" + ok);
                return;
            }
            if (!reason.IsEvent() && reason != HapticsAssertReason.IdleGap && ok) return;
            if (!_hapticsLogGates.TryGetValue(reason, out var gate)) _hapticsLogGates[reason] = gate = new HapticsRateGate(10);
            if (gate.Allow(now, out int suppressed))
                Logger.Write("audio: re-asserted audio-haptics mode on " + id + " (" + reason.Name() + ") ok=" + ok
                    + (suppressed > 0 ? " (+" + suppressed + " suppressed)" : ""));
        }
    }

    /// <summary>Something may have knocked the pads out of audio-haptics mode: mark every HD pad, re-assert
    /// now and again after <paramref name="delays"/> seconds (handled in Tick, never blocking).</summary>
    void NoteHapticsEvent(HapticsAssertReason reason, params double[] delays)
    {
        double now = Native.NowSeconds();
        lock (_hapticsGate)
        {
            foreach (var k in _hapticsKeepers.Values) k.Note(reason);
            foreach (var d in delays) _hapticsReassertAt.Add((now + d, reason));
        }
        ReassertHapticsNow(null, now);
    }

    void ReassertHapticsNow(HapticsAssertReason? reason, double now)
    {
        List<string> ids;
        lock (_hapticsGate)
        {
            ids = _hapticsKeepers.Where(p => p.Value.HasAsserted).Select(p => p.Key).ToList();
            if (reason is HapticsAssertReason r) foreach (var id in ids) _hapticsKeepers[id].Note(r);
        }
        foreach (var id in ids)
            if (_audio.HapticsReady(id)) AssertHapticsMode(id, now, forPulse: false);
    }

    /// <summary>Cursor thread, every tick: passthrough end + due delayed re-asserts.</summary>
    void TickHapticsMode(double now)
    {
        string? auto = Pause.AutoReason;
        bool ended = _lastAutoPause != null && auto == null;
        _lastAutoPause = auto;
        if (ended) NoteHapticsEvent(HapticsAssertReason.PassthroughEnded, 0.4);
        List<HapticsAssertReason>? due = null;
        lock (_hapticsGate)
        {
            for (int i = _hapticsReassertAt.Count - 1; i >= 0; i--)
            {
                if (_hapticsReassertAt[i].At > now) continue;
                (due ??= new()).Add(_hapticsReassertAt[i].Reason);
                _hapticsReassertAt.RemoveAt(i);
            }
        }
        if (due != null) foreach (var r in due.Distinct()) ReassertHapticsNow(r, now);
    }

    IReadOnlyList<PadStatus> BuildPadStatus()
    {
        bool chinese = System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var list = new List<PadStatus>();
        foreach (var pad in _pads)
        {
            if (!_caps.TryGetValue(pad.Id, out var caps)) continue;
            var edge = caps.Level(CapabilityKind.EdgeExtras);
            list.Add(new PadStatus(
                _mouseModes.SeatNumber(pad.Id) ?? 0, pad.Name, caps.Transport.Label(chinese), _mouseModes.IsEnabled(pad.Id),
                caps.Describe(chinese).Select(d => new CapabilityLine(d.Text, d.Usable)).ToList(),
                caps.Level(CapabilityKind.BuiltInMic).Usable)
            {
                Id = pad.Id,
                Primary = _mouseModes.IsPrimary(pad.Id),
                WiredClass = caps.Transport.IsWiredClass(),
                EdgeExtras = edge.Usable,
                EdgeReason = edge.Usable ? "" : CapabilityText.Reason(edge.Reason, chinese),
                EdgeReasonKind = edge.Reason,
                HdHaptics = caps.Level(CapabilityKind.AudioHaptics).Usable,
                UsableTags = caps.Describe(chinese).Where(d => d.Usable && d.Kind != CapabilityKind.Buttons).Select(d => CapabilityText.Title(d.Kind, chinese)).ToList(),
            });
        }
        foreach (var id in _shadows)
            list.Add(new PadStatus(0, id, chinese ? "重复连接，已忽略" : "duplicate, ignored", false, new List<CapabilityLine>(), false));
        return list;
    }

    /// <summary>
    /// Merges the pads that drive the mouse. While everything is paused it merges the enabled
    /// ones instead, so their pause shortcuts can still resume.
    /// </summary>
    bool UseRelativeInjection => Config.CursorInjection == "relative";

    // Report cadence of the pads that drive the cursor (adaptive stick smoothing).
    readonly Dictionary<string, ReportIntervalTracker> _reportTrackers = new(StringComparer.Ordinal);
    double _stickReportInterval;
    string _loggedCadence = "";

    void TrackReportCadence(List<PadSnapshot> mousePads)
    {
        double interval = 0;
        foreach (var pad in mousePads)
        {
            if (pad.LastReportAt <= 0) continue;   // XInput is polled every tick
            if (!_reportTrackers.TryGetValue(pad.Id, out var t)) _reportTrackers[pad.Id] = t = new ReportIntervalTracker();
            t.Observe(pad.LastReportAt);
            interval = Math.Max(interval, t.Interval);
        }
        if (_reportTrackers.Count > 8)
            foreach (var id in _reportTrackers.Keys.Where(k => !_pads.Exists(p => p.Id == k)).ToList()) _reportTrackers.Remove(id);
        _stickReportInterval = interval;
        string bucket = interval <= 0 ? "-" : interval <= StickMath.LocalReportInterval ? "local" : (interval * 1000).ToString("0");
        if (bucket != _loggedCadence)
        {
            _loggedCadence = bucket;
            Logger.Write("stick reports: " + (interval <= 0 ? "n/a" : (interval * 1000).ToString("0.0") + " ms")
                + ", smoothing tau=" + (StickMath.AdaptiveTau(interval) * 1000).ToString("0.0") + " ms");
        }
    }

    void MergePads()
    {
        bool paused = GloballyPaused;
        bool anyActive = _mouseModes.AnyActive(paused);
        var pads = _pads.Where(p => anyActive ? _mouseModes.IsActive(p.Id, paused) : _mouseModes.IsEnabled(p.Id)).ToList();
        if (_touchOwner.Update(pads)) Touchpad.Reset();
        _touchEvents.RemoveAll(e => e.DeviceId != _touchOwner.Id);
        _pad = PadMerge.Merge(pads, _touchOwner.Id);
        // A pad without the Fn bit (the stream's virtual DualSense) may be the D-pad half of a Mac
        // Fn combo whose fn_slot is still on its way: those D-pad presses get the short deferral.
        _dpadDeferPads = pads.Exists(p => p.Connected && !p.IsDualSenseEdge);
        TrackReportCadence(pads);
        Hid.RumbleTargets = pads.Select(p => p.Id).ToArray();
    }

    void Tick(double now, double dt)
    {
        ClearOverrideIfGameExited();
        TrackSecureDesktop();
        ReadPads(now);
        TickEmergency(now);
        TickHapticsMode(now);
        TickVoicePulses(now);
        HandleConsoleGesture(now);
        if (_consoleOpen)
        {
            HandleConsoleMode(now);
            return;
        }
        HandlePerControllerMouseToggles(now);
        MergePads();
        _uiPad = _pad.Clone();
        FilterRelayDpad(now);
        Sounds.Yielded = !IsActive;
        Sounds.Enabled = Config.UiSounds;

        HandleVoiceTyping(now);
        HandleCreateVoiceHold(now);
        HandleFnCombos(now);
        HandleKeyboardToggle(now);
        HandleSquareBack(now);
        HandleExtraButtons(now);

        bool active = IsActive && _pad.Connected;
        if (!active)
        {
            PointerLinearity.Restore();
            if (_leftDown || _rightDown || KeyboardVisible()) EnterPaused(Pause.AutoReason ?? "inactive");
            ResetMotion();
            ResetCursorShoulders();
            NotifyStatus();
            return;
        }
        // Absolute positioning needs no pointer pinning; only the relative fallback does.
        if (UseRelativeInjection) PointerLinearity.Apply(); else PointerLinearity.Restore();

        if (KeyboardVisible())
        {
            if (now >= _kbNavAt)
            {
                _kbNavAt = now + KeyboardNavInterval;
                var pad = _uiPad;
                Ui(() => HandleKeyboardNav(now, pad));
            }
            ResetMotion();
            ResetCursorShoulders();
            NotifyStatus();
            return;
        }
        if (MouseGuardActive(now))
        {
            ReleaseButtons();
            ResetMotion();
            ResetCursorDpad();
            _dpadNeedsRepress = true;
            ResetCursorShoulders();
            return;
        }

        if (!_fnSuppress) HandleCursorDpad(now);
        else ResetCursorDpad();
        HandleCursorShoulders(now);
        HandleCursorSideButtons(now);

        if (!StickMath.IsFinite(_smoothLX) || !StickMath.IsFinite(_smoothLY) || !StickMath.IsFinite(_fx) || !StickMath.IsFinite(_fy))
            ResetMotion();
        // Same 7 ms filter as macOS for local pads; gently longer across LAN report gaps.
        double tau = StickMath.AdaptiveTau(_stickReportInterval);
        _smoothLX = StickMath.SmoothStick(_smoothLX, _pad.LeftX, dt, tau);
        _smoothLY = StickMath.SmoothStick(_smoothLY, _pad.LeftY, dt, tau);
        string curve = Config.ResponseCurve;
        var (ux, uy, stickFactor) = StickMath.Radial(_smoothLX, _smoothLY, StickMath.LeftDeadzone, t => StickMath.ResponseCurve(t, curve));
        double lx = ux * stickFactor;
        double ly = uy * stickFactor;
        if (!StickMath.IsFinite(lx) || !StickMath.IsFinite(ly))
        {
            ResetMotion();
            lx = 0; ly = 0;
        }
        var (rx, ry) = StickMath.RightStickVelocity(_pad.RightX, _pad.RightY);

        double raw1X = _pad.Touch0.Active ? _pad.Touch0.X : 0;
        double raw1Y = _pad.Touch0.Active ? _pad.Touch0.Y : 0;
        double raw2X = _pad.Touch1.Active ? _pad.Touch1.X : 0;
        double raw2Y = _pad.Touch1.Active ? _pad.Touch1.Y : 0;
        var tpOut = Touchpad.Process(now, dt, _pad.HidLive, _touchEvents, _pad.TouchpadClick,
            raw1X, raw1Y, raw2X, raw2Y, _pad.IsDualSense);

        // On the secure desktop our own GetCursorPos can fail (it isn't our desktop): the position then
        // comes from the input service, and with none known the virtual cursor is kept, never 0,0.
        bool haveSys = InputInjector.TryGetCursorPos(out var sys);
        var sysP = new Point(sys.X, sys.Y);
        bool cursorIdle = !Touchpad.FingerDown && lx == 0 && ly == 0 && tpOut.Dx == 0 && tpOut.Dy == 0;
        bool environmentChanged = _cursorEnvironmentChanged;
        if (haveSys) _cursorEnvironmentChanged = false;
        bool cursorKnown = haveSys || _virtualCursor != null;
        if (haveSys && CursorSync.ShouldResync(_virtualCursor != null, _virtualCursor is Point vc ? Dist(sysP, vc) : 0, cursorIdle, environmentChanged))
        {
            _virtualCursor = sysP;
            _fx = 0;
            _fy = 0;
            _deltaAccX = 0;
            _deltaAccY = 0;
        }
        var p = _virtualCursor ?? sysP;

        bool switcher = _switcherOpen;
        if (switcher)
        {
            if (_pad.Cross && !_switcherCrossWas)
            {
                ReleaseAlt();
                _switcherOpen = false;
                _switcherGuard = true;
                Sounds.Play(FeedbackKind.Confirm);
                Logger.Write("switcher: ✕ confirm");
            }
            if (_pad.Circle && !_switcherCircleWas)
            {
                Tap(Vk.Escape);
                ReleaseAlt();
                _switcherOpen = false;
                _switcherGuard = true;
                Sounds.Play(FeedbackKind.Click);
                Logger.Write("switcher: ○ cancel");
            }
        }
        _switcherCrossWas = _pad.Cross;
        _switcherCircleWas = _pad.Circle;
        if (!_switcherOpen && _switcherGuard && !_pad.Cross && !_pad.Circle) _switcherGuard = false;
        bool suppressPadButtons = _switcherOpen || _switcherGuard;

        bool wantLeft = (_pad.Cross && !suppressPadButtons) || tpOut.LeftButtonDown;
        bool wantRight = (_pad.Circle && !suppressPadButtons) || tpOut.RightButtonDown;
        if (wantLeft && !_leftDown) { InputInjector.LeftDown(); _leftDown = true; Sounds.Play(FeedbackKind.Click); PulseClickHaptic(); }
        if (!wantLeft && _leftDown) { InputInjector.LeftUp(); _leftDown = false; }
        if (wantRight && !_rightDown) { InputInjector.RightDown(); _rightDown = true; Sounds.Play(FeedbackKind.Click); }
        if (!wantRight && _rightDown) { InputInjector.RightUp(); _rightDown = false; }

        // macOS 1.0x is 1850 points/s. Scale converts that baseline into physical
        // pixels so 4K / high-DPI Windows matches the same on-screen speed.
        double scale = DisplayMetrics.ScaleForPoint(p, Config.CursorSpeedMultiplier, now);
        if (!StickMath.IsFinite(scale) || scale <= 0) scale = 1.0;

        // Integrate like macOS: keep a subpixel remainder, emit toward-zero integer
        // deltas, and inject relative MOVE_NOCOALESCE. Do not re-read GetCursorPos
        // while the stick or touchpad is moving — that fight quantized the
        // motion down to a choppy, low-Hz step, especially on virtual displays.
        double stickDx = 0, stickDy = 0;
        if (lx != 0 || ly != 0)
        {
            _fx += lx * StickMath.MaxCursorSpeed * scale * dt;
            _fy += -ly * StickMath.MaxCursorSpeed * scale * dt;
            var (sx, remX) = StickMath.ConsumeTowardZero(_fx);
            var (sy, remY) = StickMath.ConsumeTowardZero(_fy);
            stickDx = sx; stickDy = sy;
            _fx = remX; _fy = remY;
        }
        else { _fx = 0; _fy = 0; }

        double totalDx = stickDx + tpOut.Dx * scale;
        double totalDy = stickDy + tpOut.Dy * scale;
        if (!StickMath.IsFinite(totalDx) || !StickMath.IsFinite(totalDy) ||
            !StickMath.IsFinite(_deltaAccX) || !StickMath.IsFinite(_deltaAccY))
        {
            ResetMotion();
            totalDx = 0; totalDy = 0;
        }
        if (totalDx != 0 || totalDy != 0)
        {
            _deltaAccX += totalDx;
            _deltaAccY += totalDy;
            var (idx, remX) = StickMath.ConsumeTowardZero(_deltaAccX);
            var (idy, remY) = StickMath.ConsumeTowardZero(_deltaAccY);
            _deltaAccX = remX;
            _deltaAccY = remY;
            if (idx != 0 || idy != 0)
            {
                if (!cursorKnown)
                {
                    // No position at all (secure desktop without the service): relative motion still works.
                    InputInjector.MouseMoveRelative(idx, idy);
                }
                else
                {
                    var next = ClampToDisplays(new Point(p.X + idx, p.Y + idy));
                    int adx = next.X - p.X;
                    int ady = next.Y - p.Y;
                    if (adx != 0 || ady != 0)
                    {
                        if (UseRelativeInjection || !InputInjector.MouseMoveAbsolute(next.X, next.Y))
                            InputInjector.MouseMoveRelative(adx, ady);
                    }
                    _virtualCursor = next;
                }
            }
        }

        if (tpOut.TapLeftClick && !_leftDown)
        {
            InputInjector.LeftDown(); InputInjector.LeftUp();
            Sounds.Play(FeedbackKind.Click);
        }
        if (tpOut.TapRightClick && !_rightDown)
        {
            InputInjector.RightDown(); InputInjector.RightUp();
            Sounds.Play(FeedbackKind.Click);
        }

        _scrollAccY += tpOut.ScrollY * scale;
        if (rx != 0 || ry != 0)
        {
            Touchpad.StopMomentum();
            _scrollAccY += ry * StickMath.MaxScrollSpeed * scale * dt;
            _scrollAccX += -rx * StickMath.MaxScrollSpeed * scale * dt;
        }
        if (now >= _wheelAt)
        {
            var (sy, remY) = StickMath.ConsumeTowardZero(_scrollAccY);
            var (sx, remX) = StickMath.ConsumeTowardZero(_scrollAccX);
            if (sy != 0 || sx != 0)
            {
                _wheelAt = now + WheelInterval;
                _scrollAccY = remY; _scrollAccX = remX;
                InputInjector.Wheel(sy, sx);
            }
        }

        NotifyStatus();
    }

    void HandlePerControllerMouseToggles(double now)
    {
        var live = _pads.Select(p => p.Id).ToList();
        _optionsGesture.KeepOnly(live);
        _rightPaddleHold.KeepOnly(live);
        // Only the mode-toggle bindings get the anti-accidental-touch hold. Any other action bound to
        // the paddle (click, back, keyboard, ...) still fires on press in HandleExtraButtons.
        bool paddleToggles = Config.EdgeRightPaddle is PadActions.ToggleMode or PadActions.TogglePause;

        foreach (var pad in _pads)
        {
            // Fires once when the continuous hold reaches 0.5 s, while still held; a shorter press
            // is ignored without toast, chime or haptic.
            if (_rightPaddleHold.Update(pad.Id, pad.RightPaddle, blocked: !paddleToggles, now))
                ToggleControllerMouseMode(pad.Id, "right-paddle-hold");

            // Create + Options is the pause chord, Options is Return on the on-screen keyboard,
            // and Fn + Options belongs to the Edge firmware.
            bool blocked = pad.Create || KeyboardVisible() || pad.FnL || pad.FnR;
            switch (_optionsGesture.Update(pad.Id, pad.Options, blocked, now, OptionsLongPressSeconds))
            {
                case OptionsPress.Long:
                    ToggleControllerMouseMode(pad.Id, "options-long");
                    break;
                case OptionsPress.Short when _mouseModes.IsActive(pad.Id, GloballyPaused) && now - _optionsLast >= OptionsDebounce:
                    _optionsLast = now;
                    Sounds.Play(FeedbackKind.Confirm);
                    ToggleForegroundFullscreen();
                    break;
            }
        }
    }

    void ToggleControllerMouseMode(string id, string source)
    {
        bool on = _mouseModes.Toggle(id, GloballyPaused);
        if (!IsActive) EnterPaused(source);
        Sounds.Play(FeedbackKind.ModeChange);
        ModeChime.Play(on);
        ShowToast(on);
        Feedback(on ? FeedbackIntent.MouseOn : FeedbackIntent.GamepadMode, new[] { id });
        Logger.Write("controller mouse mode " + id + " -> " + on + " via " + source);
        RaiseState();
    }

    /// <summary>
    /// Create + Options held 0.6 s on any pad toggles the Control Console (it used to pause / resume;
    /// pause now lives on the console's first card, the tray menu, and any paddle / Fn binding set to
    /// "Toggle Pause"). While held, neither Create (close tab / voice) nor Options acts.
    /// </summary>
    void HandleConsoleGesture(double now)
    {
        bool holding = false;
        foreach (var pad in _pads)
        {
            if (_consoleGesture.Update(pad.Id, pad.Create, pad.Options, now))
            {
                string id = pad.Id;
                bool primary = _mouseModes.IsPrimary(id);
                if (_consoleOpen) Ui(() => ConsoleUi?.Hide("Create + Options"));
                else if (Pause.AutoReason == null && !_secureDesktop) Ui(() => ConsoleUi?.Show(id, primary));
            }
            if (_consoleGesture.IsHolding(pad.Id)) holding = true;
        }
        _consoleGesture.KeepOnly(_pads.Select(p => p.Id).ToList());
        if (holding) _createCanceled = true;
    }

    /// <summary>Console open: pads drive only the console. Edges are kept in sync so nothing fires on close.</summary>
    void HandleConsoleMode(double now)
    {
        if (Pause.AutoReason != null) { Ui(() => ConsoleUi?.Hide("game in front")); }
        foreach (var pad in _pads)
        {
            uint m = pad.ButtonMask;
            uint prev = _consolePrev.TryGetValue(pad.Id, out var p) ? p : m;
            _consolePrev[pad.Id] = m;
            uint rising = m & ~prev;
            if (!_consoleGates.TryGetValue(pad.Id, out var gates)) _consoleGates[pad.Id] = gates = new RepeatGate[6];
            var stick = _consoleStick.TryGetValue(pad.Id, out var st) ? st : (0, 0, 0);
            stick = (StickMath.Hysteresis(pad.LeftX, stick.Item1), StickMath.Hysteresis(pad.LeftY, stick.Item2), StickMath.Hysteresis(pad.RightY, stick.Item3));
            _consoleStick[pad.Id] = stick;
            var events = new List<ConsoleInput>();
            (bool On, ConsoleInput Input)[] dirs =
            {
                (pad.DpadUp || stick.Item2 == 1, ConsoleInput.Up),
                (pad.DpadDown || stick.Item2 == -1, ConsoleInput.Down),
                (pad.DpadLeft || stick.Item1 == -1, ConsoleInput.Left),
                (pad.DpadRight || stick.Item1 == 1, ConsoleInput.Right),
                (stick.Item3 == 1, ConsoleInput.ScrollUp),
                (stick.Item3 == -1, ConsoleInput.ScrollDown),
            };
            for (int i = 0; i < dirs.Length; i++)
                if (gates[i].Update(dirs[i].On, now, 0.34, 0.11)) events.Add(dirs[i].Input);
            if ((rising & PadButtons.L1) != 0) events.Add(ConsoleInput.TabPrev);
            if ((rising & PadButtons.R1) != 0) events.Add(ConsoleInput.TabNext);
            if ((rising & PadButtons.Cross) != 0) events.Add(ConsoleInput.Confirm);
            if ((rising & PadButtons.Circle) != 0) events.Add(ConsoleInput.Back);
            if ((rising & PadButtons.Options) != 0 && !pad.Create) events.Add(ConsoleInput.Close);
            if (events.Count == 0) continue;
            string id = pad.Id;
            bool primary = _mouseModes.IsPrimary(id);
            var batch = events.ToArray();
            Ui(() => { foreach (var e in batch) ConsoleUi?.Handle(e, id, primary); });
            if (events.Count > 0) Sounds.Play(FeedbackKind.Tick);
        }
        // Keep every other gesture's edge state current, so releasing a button after the console
        // closes does not fire a short press.
        foreach (var pad in _pads)
        {
            _optionsGesture.Update(pad.Id, pad.Options, blocked: true, now, OptionsLongPressSeconds);
            _rightPaddleHold.Update(pad.Id, pad.RightPaddle, blocked: true, now);
        }
        MergePads();
        _yWasDown = _pad.Triangle; _squareWasDown = _pad.Square; _muteWas = _pad.Mute;
        _lpWas = _pad.LeftPaddle; _rpWas = _pad.RightPaddle; _l3Was = _pad.L3; _r3Was = _pad.R3;
        _fnLWas = _pad.FnL; _fnRWas = _pad.FnR; _fnComboUsed = true;
        _fnSlotWas[0] = _pad.DpadUp; _fnSlotWas[1] = _pad.DpadDown; _fnSlotWas[2] = _pad.DpadLeft; _fnSlotWas[3] = _pad.DpadRight;
        ReleaseButtons();
        ResetMotion();
        ResetCursorShoulders();
    }

    // ---- Stream exit / re-entry robustness ----

    bool _cursorEnvironmentChanged;
    bool _hadNoPads = true;

    /// <summary>
    /// UI thread (SystemEvents): displays changed (Vibepollo re-creates its virtual display on stream
    /// exit / re-entry), the session switched, or the machine resumed. Drop every cached monitor fact
    /// and the virtual cursor, so the next move re-reads GetCursorPos and the virtual-desktop bounds.
    /// </summary>
    public void OnEnvironmentChanged(string reason) => _commands.Post(() => ResetCursorEnvironment(reason));

    void ResetCursorEnvironment(string reason)
    {
        DisplayMetrics.Invalidate();
        ResetMotion();
        _cursorEnvironmentChanged = true;
        Logger.Write("cursor: resync after " + reason + " (virtual desktop " + Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN) + ","
            + Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN) + " " + Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN) + "x"
            + Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN) + ")");
    }

    /// <summary>
    /// Every controller left (stream exit) and one is back (stream re-entry): start fresh. 1P is back
    /// in mouse mode (seat rule 7), a manual pause from before is cleared, the console / keyboard do
    /// not keep suppressing input, and the cursor is resynced.
    /// </summary>
    void OnControllersReturned()
    {
        if (ManualPaused)
        {
            ManualPaused = false;
            _mouseModes.ClearOverrides();
            Logger.Write("controllers returned: manual pause cleared");
        }
        ResetCursorEnvironment("controllers returned");
        RaiseState();
    }

    void OnAllControllersLeft()
    {
        if (_consoleOpen) Ui(() => ConsoleUi?.Hide("controllers left"));
        if (_keyboardOpen) Ui(() => HideKeyboard("controllers left"));
        ReleaseButtons();
        ReleaseAlt();
        _switcherOpen = false;
        Logger.Write("all controllers left");
    }

    // ---- Console commands (posted by the UI thread) ----

    /// <summary>UI thread: the console host. Set once by TrayApp.</summary>
    public ConsoleHost? ConsoleUi { get; set; }

    public void SetConsoleOpen(bool open) => _commands.Post(() =>
    {
        if (_consoleOpen == open) return;
        _consoleOpen = open;
        _consolePrev.Clear();
        foreach (var pad in _pads) _consolePrev[pad.Id] = pad.ButtonMask;
        _consoleGates.Clear();
        if (!open)
        {
            _kbMouseGuard = true;
            _kbMouseGuardUntil = Native.NowSeconds() + 0.15;
        }
        Logger.Write("console " + (open ? "opened" : "closed"));
        RaiseState();
    });

    public void ToggleMouseMode(string padId) => _commands.Post(() => ToggleControllerMouseMode(padId, "console"));
    public void SetHud(bool on) => _commands.Post(() => { Config.HudEnabled = on; SaveConfig(); });
    public void SetVoiceTrigger(string trigger) => _commands.Post(() => { Config.VoiceTypingTrigger = trigger; SaveConfig(); });
    public void SetEdgeRelay(bool enabled, int port, string secret) => _commands.Post(() =>
    {
        Config.EdgeRelayEnabled = enabled;
        Config.EdgeRelayPort = port;
        Config.EdgeRelaySecret = secret;
        SaveConfig();
        StartEdgeRelay();
    });
    public void PlayTest(string? padId) => _commands.Post(() =>
        Feedback(FeedbackIntent.MouseOn, padId != null ? new[] { padId } : FeedbackTargets()));

    void HandleKeyboardToggle(double now)
    {
        bool down = _pad.Triangle;
        bool was = _yWasDown;
        _yWasDown = down;
        if (!down || was) return;
        if (!IsActive && !ManualPaused) { /* still allow? Mac requires isActive */ }
        if (!IsActive) return;
        // The keyboard panel can't appear on the secure desktop; opening it would only trap the pad.
        if (_secureDesktop && !_keyboardOpen) return;
        if (now - _lastKeyboardToggle < KeyboardDebounce) return;
        _lastKeyboardToggle = now;
        Ui(() => ToggleKeyboard("△/Y"));
    }

    void HandleSquareBack(double now)
    {
        bool down = _pad.Square;
        bool was = _squareWasDown;
        _squareWasDown = down;
        if (!down || was) return;
        if (!IsActive || !_pad.Connected) return;
        if (KeyboardVisible() || _kbMouseGuard) return;
        if (now - _backLastFire < BackDebounce) return;
        _backLastFire = now;
        SendBrowserBack("□/X");
    }

    void HandleExtraButtons(double now)
    {
        if (Config.EdgeLeftPaddle == PadActions.VoiceTyping)
            HandleVoiceHybrid(_pad.LeftPaddle, ref _lpWas, ref _lpPttStarted, ref _lpPttDownAt, "left-paddle", now);
        else
            EdgePress(_pad.LeftPaddle, ref _lpWas, Config.EdgeLeftPaddle, now);
        // Right-paddle mouse-mode toggles are handled per controller above.
        if (Config.EdgeRightPaddle != PadActions.ToggleMode && Config.EdgeRightPaddle != PadActions.TogglePause)
            EdgePress(_pad.RightPaddle, ref _rpWas, Config.EdgeRightPaddle, now);
        // Fn is a combo modifier. Fire the standalone FnL / FnR binding (None by default) only on
        // release if nothing else (Fn + d-pad slot, or the Edge's own Fn + △○✕□) was pressed.
        if (_fnAnyComboUsed) _fnComboUsed = true;
        EdgeRelease(_pad.FnL, ref _fnLWas, Config.EdgeFnL, now);
        EdgeRelease(_pad.FnR, ref _fnRWas, Config.EdgeFnR, now);
        if (!_pad.FnL && !_pad.FnR) _fnComboUsed = false;
        if (!KeyboardVisible())
        {
            EdgePress(_pad.L3, ref _l3Was, Config.L3, now);
            if (!KeyboardVisible())
                EdgePress(_pad.R3, ref _r3Was, Config.R3, now);
        }
        else
        {
            _l3Was = _pad.L3;
            _r3Was = _pad.R3;
        }
    }

    void HandleFnCombos(double now)
    {
        bool fnHeld = _pad.FnL || _pad.FnR;
        _fnSuppress = fnHeld && IsActive && _pad.Connected && !KeyboardVisible();
        bool[] down =
        {
            _pad.DpadUp, _pad.DpadDown, _pad.DpadLeft, _pad.DpadRight
        };
        for (int i = 0; i < down.Length; i++)
        {
            bool rising = down[i] && !_fnSlotWas[i];
            _fnSlotWas[i] = down[i];
            if (!_fnSuppress || !rising) continue;
            _fnComboUsed = true;
            LaunchFnSlot(FnShortcuts.Slots[i]);
        }
        _ = now;
    }

    void LaunchFnSlot(string slot)
    {
        if (!Config.FnShortcuts.TryGetValue(slot, out var path) || string.IsNullOrWhiteSpace(path))
        {
            Logger.Write("fn shortcut: " + slot + " is not set");
            return;
        }
        // Process enumeration, COM shortcut resolution and window activation can take a while.
        var targets = FeedbackTargets();
        _actions.Post("fn shortcut " + slot, () =>
        {
            if (!AppLauncher.LaunchOrActivate(path, out var name)) return;
            _commands.Post(() => Feedback(FeedbackIntent.AppLaunch, targets));
            if (!_state.Config.HudEnabled) return;
            Ui(() =>
            {
                Toast ??= new ToastForm();
                Toast.ShowApp(name);
            });
        });
    }

    void SetFnShortcutCore(string slot, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) Config.FnShortcuts.Remove(slot);
        else Config.FnShortcuts[slot] = path.Trim();
        Config.Normalize();
        SaveConfig();
        Logger.Write("fn shortcut " + slot + " = " + (Config.FnShortcuts.TryGetValue(slot, out var saved) ? saved : "(cleared)"));
    }

    void EdgeRelease(bool down, ref bool was, string action, double now)
    {
        bool falling = !down && was;
        was = down;
        if (!falling || _fnComboUsed) return;
        FireBoundAction(action, now);
    }

    void EdgePress(bool down, ref bool was, string action, double now)
    {
        bool rising = down && !was;
        was = down;
        if (!rising) return;
        FireBoundAction(action, now);
    }

    void FireBoundAction(string action, double now)
    {
        if (action == PadActions.None) return;
        if (action == PadActions.TogglePause || action == PadActions.ToggleMode)
        {
            if (now - _extraLast < 0.25) return;
            _extraLast = now;
            ToggleManualPauseCore();
            bool on = IsActive;
            ModeChime.Play(on);
            ShowToast(on);
            Feedback(on ? FeedbackIntent.MouseOn : FeedbackIntent.GamepadMode, Hid.RumbleTargets);
            return;
        }
        if (action == PadActions.VoiceTyping)
        {
            if (!IsActive) return;
            if (now - _extraLast < 0.25) return;
            _extraLast = now;
            TriggerVoiceTyping("paddle");
            return;
        }
        if (!IsActive && action != PadActions.ToggleKeyboard) return;
        if (now - _extraLast < 0.18) return;
        _extraLast = now;
        RunAction(action);
    }

    void RunAction(string action)
    {
        switch (action)
        {
            case PadActions.BrowserBack: SendBrowserBack("bind"); break;
            case PadActions.BrowserForward: SendBrowserForward("bind"); break;
            case PadActions.ToggleKeyboard: Ui(() => ToggleKeyboard("bind")); break;
            case PadActions.LeftClick: InputInjector.LeftDown(); InputInjector.LeftUp(); break;
            case PadActions.RightClick: InputInjector.RightDown(); InputInjector.RightUp(); break;
            case PadActions.ShowDesktop: Chord(Vk.LWin, 0x44); break;
            case PadActions.PlayPause: Tap(Vk.MediaPlayPause); break;
            case PadActions.Minimize: MinimizeForeground(); break;
            case PadActions.WindowSwitcher: OpenSwitcher(); break;
            case PadActions.Fullscreen: ToggleForegroundFullscreen(); break;
            case PadActions.VolumeUp: Tap(Vk.VolumeUp); break;
            case PadActions.VolumeDown: Tap(Vk.VolumeDown); break;
        }
    }

    // Key taps / chords sleep 8 ms between events: run them on the keys worker, in order.
    void Tap(ushort vk) => _keys.Post("tap", () => InputInjector.Tap(vk));
    void Chord(params ushort[] keys) => _keys.Post("chord", () => InputInjector.Chord(keys));

    /// <summary>
    /// Every tick (so edges are never missed): the D-pad state the cursor-mode D-pad actions see,
    /// with Edge Relay fn_slot combos removed. Deferral only while the relay receiver runs and a
    /// pad without the Fn bit drives the mouse; a real Edge on this PC is passed through unchanged
    /// (its Fn combos use <see cref="_fnSuppress"/>). See RelayDpadGuard for ordering and limits.
    /// </summary>
    void FilterRelayDpad(double now)
    {
        bool defer = _relay != null && _dpadDeferPads;
        bool[] raw = { _pad.DpadUp, _pad.DpadDown, _pad.DpadLeft, _pad.DpadRight };
        for (int i = 0; i < raw.Length; i++)
        {
            _dpadEff[i] = _relayDpad.Filter(i, raw[i], defer, now, out bool suppressed);
            if (suppressed) Logger.Write("edgeRelay: suppressed D-pad " + FnShortcuts.Slots[i] + " (fn_slot combo)");
        }
    }

    void HandleCursorDpad(double now)
    {
        bool up = _dpadEff[0], down = _dpadEff[1], left = _dpadEff[2], right = _dpadEff[3];
        var mode = _switcherOpen ? DpadMode.Switcher : (Pause.FullscreenVideo ? DpadMode.FullscreenVideo : DpadMode.Normal);
        if (mode != _lastDpadMode)
        {
            ResetCursorDpad();
            if (up || down || left || right) _dpadNeedsRepress = true;
            _lastDpadMode = mode;
            Logger.Write("dpad mode -> " + mode);
        }
        if (_dpadNeedsRepress)
        {
            if (up || down || left || right) return;
            _dpadNeedsRepress = false;
        }
        switch (mode)
        {
            case DpadMode.Switcher:
                if (_dpadUp.Update(up, now, 0.36, 0.11)) { Tap(Vk.Up); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadDown.Update(down, now, 0.36, 0.11)) { Tap(Vk.Down); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadLeft.Update(left, now, 0.34, 0.09)) { Tap(Vk.Left); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadRight.Update(right, now, 0.34, 0.09)) { Tap(Vk.Right); Sounds.Play(FeedbackKind.Tick); }
                break;
            case DpadMode.FullscreenVideo:
                if (_dpadUp.Update(up, now, 0.34, 0.09)) { Tap(Vk.VolumeUp); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadDown.Update(down, now, 0.34, 0.09)) { Tap(Vk.VolumeDown); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadLeft.Update(left, now, 0.36, 0.12)) { Tap(Vk.Left); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadRight.Update(right, now, 0.36, 0.12)) { Tap(Vk.Right); Sounds.Play(FeedbackKind.Tick); }
                break;
            default:
                if (_dpadUp.Update(up, now, 0.36, 0.11)) { Tap(Vk.Prior); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadDown.Update(down, now, 0.36, 0.11)) { Tap(Vk.Next); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadLeft.Update(left, now, 0.34, 0.09)) { Tap(Vk.VolumeDown); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadRight.Update(right, now, 0.34, 0.09)) { Tap(Vk.VolumeUp); Sounds.Play(FeedbackKind.Tick); }
                break;
        }
    }

    void HandleCursorShoulders(double now)
    {
        bool l1 = _pad.L1, r1 = _pad.R1;
        if (l1 && !_l1Was) { _l1DownAt = now; _l1Canceled = r1 || _pad.L3 || _pad.R3; }
        if (l1 && (r1 || _pad.L3 || _pad.R3)) _l1Canceled = true;
        if (!l1 && _l1Was)
        {
            if (!_l1Canceled && _l1DownAt is double t && now - t < ShoulderTapMax && now - _l1LastFire >= ShoulderDebounce)
            {
                _l1LastFire = now;
                Sounds.Play(FeedbackKind.Confirm);
                MinimizeForeground();
            }
            _l1DownAt = null; _l1Canceled = false;
        }
        _l1Was = l1;

        if (r1 && !_r1Was) { _r1DownAt = now; _r1Canceled = l1 || _pad.L3 || _pad.R3; }
        if (r1 && (l1 || _pad.L3 || _pad.R3)) _r1Canceled = true;
        if (!r1 && _r1Was)
        {
            if (!_r1Canceled && _r1DownAt is double t && now - t < ShoulderTapMax && now - _r1LastFire >= ShoulderDebounce)
            {
                _r1LastFire = now;
                Sounds.Play(FeedbackKind.ModeChange);
                OpenSwitcher();
            }
            _r1DownAt = null; _r1Canceled = false;
        }
        _r1Was = r1;

        if (!_l2Engaged && _pad.LeftTrigger > TriggerEngage)
        {
            _l2Engaged = true;
            if (now - _l2Last >= 0.35)
            {
                _l2Last = now;
                Sounds.Play(FeedbackKind.Confirm);
                Chord(Vk.LWin, 0x44);
                Logger.Write("show desktop: Win+D (L2)");
            }
        }
        else if (_l2Engaged && _pad.LeftTrigger < TriggerRelease) _l2Engaged = false;

        if (!_r2Engaged && _pad.RightTrigger > TriggerEngage)
        {
            _r2Engaged = true;
            if (now - _r2Last >= 0.30)
            {
                _r2Last = now;
                Tap(Vk.MediaPlayPause);
                Sounds.Play(FeedbackKind.Click);
                Logger.Write("play/pause: R2");
            }
        }
        else if (_r2Engaged && _pad.RightTrigger < TriggerRelease) _r2Engaged = false;
    }

    void HandleCursorSideButtons(double now)
    {
        if (_pad.Create && _pad.Options) return;

        if (_pad.Create && !_createWas)
        {
            _createDownAt = now;
            _createLongFired = false;
            _createCanceled = false;
        }
        if (!_pad.Create && _createWas)
        {
            if (!_createCanceled && !_createLongFired && _createDownAt is double t1 && now - t1 < CreateVoiceHoldSeconds)
            {
                CloseTabOrWindow();
            }
            _createDownAt = null; _createLongFired = false; _createCanceled = false;
        }
        _createWas = _pad.Create;
    }

    void ClearOverrideIfGameExited()
    {
        // A UAC prompt / lock screen hides the game for a moment: that is not a game exit.
        var (reason, secure) = Pause.Snapshot;
        if (_gameExit.Update(reason, secure, ManualPaused, _mouseModes.AnyOverride))
        {
            _mouseModes.ClearOverrides();
            Logger.Write("cleared Options override after game exit");
            RaiseState();
        }
    }

    /// <summary>
    /// The UAC secure desktop / lock screen came up or went away. Controllers keep being read and Mouse
    /// Mode keeps running (PauseMonitor never auto-pauses there). The console and on-screen keyboard
    /// live on the normal desktop, where they can't be seen, so they are closed instead of silently
    /// swallowing the pad; the cursor resyncs to the position on the new desktop.
    /// </summary>
    void TrackSecureDesktop()
    {
        bool secure = Pause.SecureDesktop;
        if (secure == _secureDesktop) return;
        _secureDesktop = secure;
        if (secure)
        {
            if (_consoleOpen) Ui(() => ConsoleUi?.Hide("secure desktop"));
            if (_keyboardOpen) Ui(() => HideKeyboard("secure desktop"));
        }
        ResetCursorEnvironment(secure ? "secure desktop opened" : "secure desktop closed");
        RaiseState();
    }

    void ShowToast(bool mouseOn)
    {
        if (!Config.HudEnabled) return;
        Ui(() =>
        {
            Toast ??= new ToastForm();
            Toast.ShowMode(mouseOn);
        });
    }

    /// <summary>UI thread. <paramref name="pad"/> is an immutable copy taken on the cursor thread.</summary>
    void HandleKeyboardNav(double now, PadSnapshot pad)
    {
        var kb = Keyboard;
        if (kb == null || !kb.Visible || kb.Rows.Count == 0) return;

        _kbStickH = StickMath.Hysteresis(pad.LeftX, _kbStickH);
        _kbStickV = StickMath.Hysteresis(pad.LeftY, _kbStickV);
        bool left = pad.DpadLeft || _kbStickH == -1;
        bool right = pad.DpadRight || _kbStickH == 1;
        bool up = pad.DpadUp || _kbStickV == 1;
        bool down = pad.DpadDown || _kbStickV == -1;
        bool[] dirs = { left && !right, right && !left, up && !down, down && !up };
        for (int i = 0; i < 4; i++)
        {
            if (!_kbDir[i].Update(dirs[i], now)) continue;
            if (i == 0) kb.MoveHorizontal(-1);
            else if (i == 1) kb.MoveHorizontal(1);
            else if (i == 2) kb.MoveVertical(-1);
            else kb.MoveVertical(1);
            Sounds.Play(FeedbackKind.Tick);
        }

        if (pad.Cross && !_kbPrevCross)
        {
            var cap = kb.Rows[kb.SelRow][kb.SelCol];
            kb.Pulse(cap);
            KeyTapped(cap);
            Sounds.Play(FeedbackKind.Click);
        }
        _kbPrevCross = pad.Cross;

        if (_kbDelete.Update(pad.Square, now, 0.38, 0.07))
        {
            kb.Pulse(kb.CapNamed("delete"));
            InputInjector.Tap(Vk.Back);
            Sounds.Play(FeedbackKind.Click);
        }
        if (_kbSpace.Update(pad.R1, now, 0.38, 0.09))
        {
            kb.Pulse(kb.CapNamed("space"));
            SendKeyboardKey(Vk.Space);
            kb.ConsumeOneShot();
            Sounds.Play(FeedbackKind.Click);
        }
        if (pad.L1 && !_kbPrevL1) { kb.ToggleShift(); kb.Pulse(kb.ShiftKey); Sounds.Play(FeedbackKind.Tick); }
        _kbPrevL1 = pad.L1;
        if (pad.LeftTrigger > 0.5 && !_kbPrevL2)
        {
            if (kb.LangKey != null) kb.Flash(kb.LangKey);
            InputInjector.Chord(Vk.LWin, Vk.Space);
            Sounds.Play(FeedbackKind.Tick);
        }
        _kbPrevL2 = pad.LeftTrigger > 0.5;
        bool r2 = pad.RightTrigger > 0.5;
        if ((r2 && !_kbPrevR2) || (pad.Options && !_kbPrevOptions))
        {
            kb.Pulse(kb.CapNamed("return"));
            SendKeyboardKey(Vk.Return);
            kb.ConsumeOneShot();
            Sounds.Play(FeedbackKind.Confirm);
        }
        _kbPrevR2 = r2; _kbPrevOptions = pad.Options;
        if (pad.R3 && !_kbPrevR3) { kb.Flip(); Sounds.Play(FeedbackKind.Tick); }
        _kbPrevR3 = pad.R3;
        if (pad.Circle && !_kbPrevCircle)
        {
            _kbPrevCircle = true;
            HideKeyboard("○/B");
            return;
        }
        _kbPrevCircle = pad.Circle;
    }

    // ---- On-screen keyboard: the form lives on the UI thread; engine-side effects are commands ----

    /// <summary>UI thread.</summary>
    void ToggleKeyboard(string source)
    {
        if (Keyboard?.Visible == true) HideKeyboard(source);
        else ShowKeyboard(source);
    }

    /// <summary>UI thread.</summary>
    void ShowKeyboard(string source)
    {
        try
        {
            if (!_state.IsActive && source != "menu") return;
            Keyboard ??= CreateKeyboard();
            Keyboard.ResetModifiers();
            Native.GetCursorPos(out var pt);
            Keyboard.ApplyLayoutForPoint(new Point(pt.X, pt.Y));
            if (!Keyboard.UserMoved) Keyboard.PlaceForAnchor(new Point(pt.X, pt.Y));
            if (!Keyboard.HasSelection) { Keyboard.SelectKey(2, 5, false); Keyboard.HasSelection = true; }
            else Keyboard.SelectKey(Keyboard.SelRow, Keyboard.SelCol, false);
            ResetKbNav(_uiPad);
            Keyboard.ShowNoActivate();
            _commands.Post(() => OnKeyboardShown(source));
        }
        catch (Exception ex)
        {
            Logger.Write("keyboard show failed: " + ex);
        }
    }

    /// <summary>Cursor thread.</summary>
    void OnKeyboardShown(string source)
    {
        ReleaseButtons();
        _kbMouseGuard = false;
        _keyboardOpen = true;
        Sounds.Play(FeedbackKind.ModeChange);
        Logger.Write("keyboard shown (" + source + ")");
        RaiseState();
    }

    KeyboardForm CreateKeyboard()
    {
        var kb = new KeyboardForm();
        kb.KeyActivated += KeyTapped;
        return kb;
    }

    /// <summary>UI thread.</summary>
    void HideKeyboard(string reason)
    {
        if (Keyboard == null) return;
        if (Keyboard.Visible)
        {
            Keyboard.ResetModifiers();
            Keyboard.Hide();
        }
        // Always tell the engine (idempotent there), so it can never stay in keyboard mode.
        _commands.Post(() => OnKeyboardHidden(reason));
    }

    /// <summary>Cursor thread: motion / touchpad state is only ever reset here.</summary>
    void OnKeyboardHidden(string reason)
    {
        if (!_keyboardOpen) return;
        _keyboardOpen = false;
        ResetMotion();
        _kbMouseGuard = true;
        _kbMouseGuardUntil = Native.NowSeconds() + 0.15;
        Sounds.Play(FeedbackKind.ModeChange);
        Logger.Write("keyboard hidden (" + reason + ")");
        RaiseState();
    }

    void KeyTapped(KeyCap cap)
    {
        var kb = Keyboard;
        if (kb == null) return;
        switch (cap.BaseLabel)
        {
            case "close": HideKeyboard("close key"); break;
            case "shift": kb.ToggleShift(); break;
            case "ctrl": kb.ToggleCtrl(); break;
            case "lang":
                kb.Flash(cap);
                InputInjector.Chord(Vk.LWin, Vk.Space);
                break;
            default:
                SendKeyboardKey(cap.KeyCode);
                kb.ConsumeOneShot();
                break;
        }
    }

    void SendKeyboardKey(ushort code)
    {
        var kb = Keyboard;
        bool shift = kb?.ShiftLatched == true;
        bool ctrl = kb?.CtrlLatched == true;
        if (ctrl) InputInjector.KeyDown(Vk.Control);
        if (shift) InputInjector.KeyDown(Vk.Shift);
        InputInjector.Tap(code);
        if (shift) InputInjector.KeyUp(Vk.Shift);
        if (ctrl) InputInjector.KeyUp(Vk.Control);
    }

    /// <summary>UI thread.</summary>
    void ResetKbNav(PadSnapshot pad)
    {
        _kbDir = new RepeatGate[] { new(), new(), new(), new() };
        _kbStickH = _kbStickV = 0;
        _kbDelete = new RepeatGate();
        _kbSpace = new RepeatGate();
        _kbPrevCross = pad.Cross; _kbPrevCircle = pad.Circle; _kbPrevL1 = pad.L1;
        _kbPrevL2 = pad.LeftTrigger > 0.5; _kbPrevR2 = pad.RightTrigger > 0.5;
        _kbPrevOptions = pad.Options; _kbPrevR3 = pad.R3;
    }

    bool MouseGuardActive(double now)
    {
        if (!StickMath.MouseGuardActive(_kbMouseGuard, _pad.Cross || _pad.Circle || _pad.Square || _pad.L1 || _pad.R1 || _pad.Triangle, now, _kbMouseGuardUntil))
        {
            _kbMouseGuard = false;
            return false;
        }
        return _kbMouseGuard;
    }

    bool KeyboardVisible() => _keyboardOpen;

    void OpenSwitcher()
    {
        if (_switcherOpen)
        {
            _keys.Post("switcher next", () =>
            {
                InputInjector.KeyDown(Vk.Tab);
                Thread.Sleep(8);
                InputInjector.KeyUp(Vk.Tab);
            });
            return;
        }
        _altHeld = true;
        _switcherOpen = true;
        // Alt stays down until ✕ / ○ / pause; the release goes through the same queue, so order holds.
        _keys.Post("switcher open", () =>
        {
            InputInjector.KeyDown(Vk.Menu);
            Thread.Sleep(4);
            InputInjector.KeyDown(Vk.Tab);
            Thread.Sleep(8);
            InputInjector.KeyUp(Vk.Tab);
        });
        Logger.Write("switcher: Alt+Tab (R1)");
    }

    void ReleaseAlt()
    {
        if (!_altHeld) return;
        _altHeld = false;
        _keys.Post("switcher release", () => InputInjector.KeyUp(Vk.Menu));
    }

    void MinimizeForeground()
    {
        // ShowWindow on another process's window can block if that window hangs.
        _keys.Post("minimize", () =>
        {
            IntPtr hwnd = Native.GetForegroundWindow();
            if (hwnd != IntPtr.Zero) Native.ShowWindow(hwnd, 6); // SW_MINIMIZE
            else InputInjector.Chord(Vk.LWin, Vk.Down);
        });
        Logger.Write("minimize (L1)");
    }

    /// <summary>
    /// Create short press (see CreateShortPress): Ctrl+W in browsers, WM_CLOSE posted to the foreground
    /// top-level window of any other app, and nothing for the desktop / taskbar / Start / lock screen /
    /// our own windows. Never Alt+F4 (on the desktop that is the "Shut down Windows" dialog).
    /// The foreground is read fresh on the key worker (process lookup costs milliseconds), not from
    /// PauseMonitor's 200 ms-old snapshot.
    /// </summary>
    void CloseTabOrWindow()
    {
        _keys.Post("create short", () =>
        {
            IntPtr fg = Native.GetForegroundWindow();
            IntPtr root = fg == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(fg, Native.GA_ROOT);
            if (root == IntPtr.Zero) root = fg;
            string cls = "", proc = "";
            bool own = false, visible = false;
            if (root != IntPtr.Zero && Native.IsWindow(root))
            {
                var sb = new StringBuilder(256);
                Native.GetClassName(root, sb, sb.Capacity);
                cls = sb.ToString();
                visible = Native.IsWindowVisible(root);
                Native.GetWindowThreadProcessId(root, out uint pid);
                own = pid == (uint)Environment.ProcessId;
                try { using var p = Process.GetProcessById((int)pid); proc = p.ProcessName; }
                catch { proc = ""; }
            }
            switch (CreateShortPress.Decide(proc, cls, own, visible))
            {
                case CreateShortPressAction.CloseTab:
                    InputInjector.Chord(Vk.Control, 0x57);
                    Sounds.Play(FeedbackKind.Confirm);
                    Logger.Write("close tab: Ctrl+W (Create short) front=" + proc);
                    break;
                case CreateShortPressAction.CloseWindow:
                    bool posted = Native.PostMessage(root, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    if (posted) Sounds.Play(FeedbackKind.Confirm);
                    Logger.Write("close window: WM_CLOSE (Create short) front=" + proc + " class=" + cls +
                        (posted ? "" : " FAILED err=" + Marshal.GetLastWin32Error()));
                    break;
                default:
                    Logger.Write("create short: no action for front=" + proc + " class=" + cls);
                    break;
            }
        });
    }

    void HandleVoiceTyping(double now)
    {
        if (!Config.VoiceMicEnabled)
        {
            _muteWas = _pad.Mute;
            _micPttStarted = false;
            return;
        }
        HandleVoiceHybrid(_pad.Mute, ref _muteWas, ref _micPttStarted, ref _micPttDownAt, "mic", now);
    }

    void HandleVoiceHybrid(bool down, ref bool was, ref bool startedSession, ref double downAt, string source, double now)
    {
        bool rising = down && !was;
        bool falling = !down && was;
        was = down;
        // Stops never depend on IsActive: a notification / short auto-pause during the hold must not
        // swallow the release and leave Voice Typing listening (VoicePtt).
        switch (VoicePtt.Decide(rising, falling, _voiceTypingActive, IsActive, startedSession, now - downAt))
        {
            case VoicePttAction.Start:
                TriggerVoiceTyping(source + "-start", force: true);
                startedSession = _voiceTypingActive;
                downAt = now;
                break;
            case VoicePttAction.Stop:
                TriggerVoiceTyping(source + (rising ? "-stop" : "-ptt"), force: true);
                startedSession = false;
                break;
            default:
                if (rising || falling) startedSession = false;
                break;
        }
    }

    void HandleCreateVoiceHold(double now)
    {
        if (!IsActive || !Config.VoiceCreateLongEnabled) return;
        if (_pad.Create && _pad.Options) return;
        if (_pad.Create && !_createLongFired && _createDownAt is double t0 && now - t0 >= CreateVoiceHoldSeconds)
        {
            _createLongFired = true;
            TriggerVoiceTyping("create-long");
        }
    }

    double _voiceLast = -10;
    const double VoiceDebounce = 0.08;
    bool _voiceTypingActive;
    bool _lpPttStarted, _micPttStarted, _relayVoicePttStarted;
    double _lpPttDownAt, _micPttDownAt, _relayVoicePttDownAt;
    bool _relayVoiceWas;

    // Bumped on every start; a pending stop/dismiss that sees a newer value never sends Esc.
    int _voiceGeneration;
    VoiceTypingStopper? _voiceStopper;

    void TriggerVoiceTyping(string source, bool force = false)
    {
        bool stopping = _voiceTypingActive;
        // Starting needs an active engine; stopping a session we started is always allowed.
        if (!stopping && !IsActive) return;
        double now = Native.NowSeconds();
        if (!force && now - _voiceLast < VoiceDebounce) return;
        _voiceLast = now;
        // Win+H is the system Voice Typing toggle: first press starts, second press stops. On stop the
        // stopper lets Windows commit the final words, then closes the panel only if it stayed open.
        _voiceStopper ??= new VoiceTypingStopper(new WinVoiceTypingHost(_keys));
        if (stopping)
        {
            int gen = Volatile.Read(ref _voiceGeneration);
            _voiceStopper.Stop(() => Volatile.Read(ref _voiceGeneration) != gen);
        }
        else
        {
            Interlocked.Increment(ref _voiceGeneration);
            _voiceStopper.Start();
        }
        _voiceTypingActive = !_voiceTypingActive;
        // The mic opening / closing and the system's voice typing UI can leave the pad in rumble
        // emulation: re-assert audio-haptics mode now and shortly after (non-blocking).
        NoteHapticsEvent(_voiceTypingActive ? HapticsAssertReason.DictationStarted : HapticsAssertReason.DictationEnded, 0.4, 1.5);
        Feedback(_voiceTypingActive ? FeedbackIntent.VoiceOn : FeedbackIntent.VoiceOff, FeedbackTargets());
        Logger.Write("voice typing: Win+H (" + source + ") active=" + _voiceTypingActive);
        if (Config.HudEnabled) Ui(() =>
        {
            Toast ??= new ToastForm();
            Toast.ShowVoice();
        });
    }

    /// <summary>
    /// Options short press. The whole toggle (F11, or Esc then a 150 ms re-check and F11 only if the
    /// window is still full screen) runs on the key worker: it sleeps, and FIFO order means a second
    /// press always sees the real state left by the first. The cursor thread only posts.
    /// </summary>
    void ToggleForegroundFullscreen()
    {
        if (!IsActive) return;
        _keys.Post("fullscreen toggle", () =>
        {
            var result = _fullscreen.Toggle();
            if (result == FullscreenToggleResult.NoWindow) Logger.Write("fullscreen: no foreground window");
        });
    }

    void SendBrowserBack(string source)
    {
        Chord(Vk.Menu, Vk.Left);
        Sounds.Play(FeedbackKind.Click);
        Logger.Write("browser back (" + source + ")");
    }

    void SendBrowserForward(string source)
    {
        Chord(Vk.Menu, Vk.Right);
        Sounds.Play(FeedbackKind.Click);
        Logger.Write("browser forward (" + source + ")");
    }

    void EnterPaused(string reason)
    {
        ReleaseButtons();
        ReleaseAlt();
        _switcherOpen = false;
        if (_keyboardOpen) Ui(() => HideKeyboard(reason));
        Touchpad.Reset();
    }

    void ReleaseButtons()
    {
        if (_leftDown) { InputInjector.LeftUp(); _leftDown = false; }
        if (_rightDown) { InputInjector.RightUp(); _rightDown = false; }
        _scrollAccX = _scrollAccY = 0;
        Touchpad.Reset();
    }

    void ResetMotion()
    {
        _virtualCursor = null;
        _fx = _fy = 0; _deltaAccX = _deltaAccY = 0; _scrollAccX = _scrollAccY = 0;
        _smoothLX = _smoothLY = 0;
        Touchpad.Reset();
        ResetCursorDpad();
        _dpadNeedsRepress = true;
    }

    void ResetCursorDpad()
    {
        _dpadUp = _dpadDown = _dpadLeft = _dpadRight = new RepeatGate();
    }

    void ResetCursorShoulders()
    {
        _l1Was = _pad.L1; _r1Was = _pad.R1;
        _l1DownAt = _r1DownAt = null;
        _l1Canceled = _r1Canceled = true;
        _l2Engaged = _pad.LeftTrigger >= TriggerRelease;
        _r2Engaged = _pad.RightTrigger >= TriggerRelease;
        _createWas = _pad.Create;
        _createDownAt = null;
        _createLongFired = false;
        _createCanceled = true;
    }

    static Point ClampToDisplays(Point p)
    {
        int vx = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        int vy = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        int vw = Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN);
        int vh = Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN);
        int x = Math.Clamp(p.X, vx, vx + Math.Max(1, vw) - 1);
        int y = Math.Clamp(p.Y, vy, vy + Math.Max(1, vh) - 1);
        return new Point(x, y);
    }

    static double Dist(Point a, Point b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    void NotifyStatus() => PublishState();

    void RaiseState() => PublishState(force: true);

    /// <summary>Cursor thread: publish a fresh immutable snapshot when anything visible changed.</summary>
    void PublishState(bool force = false)
    {
        string status = ComputeStatusText();
        bool active = IsActive;
        string key = status + "|" + ConnectedControllers + "|" + active + "|" + ManualPaused + "|" + _keyboardOpen + "|" + _consoleOpen + "|" + _configRevision + "|" + _padsRevision;
        if (!force && key == _lastStatus) return;
        _lastStatus = key;
        var config = _publishedConfigRevision == _configRevision ? _state.Config : Config.Clone();
        _publishedConfigRevision = _configRevision;
        var pads = _publishedPadsRevision == _padsRevision ? _state.Pads : BuildPadStatus();
        _publishedPadsRevision = _padsRevision;
        _state = new EngineState(active, status, ConnectedControllers, ManualPaused, _keyboardOpen, config) { Pads = pads, ConsoleOpen = _consoleOpen, RelayLastReceived = _relay?.LastReceivedDescription ?? "" };
        Ui(() => StateChanged?.Invoke());
    }

    /// <summary>Runs on the UI thread (posted when called from another thread). Dropped while the
    /// UI handle does not exist, so UI code never runs on the cursor thread.</summary>
    void Ui(Action a)
    {
        try
        {
            if (_ui.IsDisposed || !_ui.IsHandleCreated) return;
            if (_ui.InvokeRequired) _ui.BeginInvoke(a);
            else a();
        }
        catch { /* shutting down */ }
    }

    /// <summary>
    /// UI thread (tray exit). Stop and join the cursor thread first, so no tick can re-apply the
    /// pointer settings after they are restored; then the engine state is ours to clean up.
    /// </summary>
    /// <summary>
    /// SendInput was blocked by UIPI (err=5): an elevated window is in front and we are not elevated.
    /// Already throttled (InputInjector / SendInputFailureThrottle); shown even with the HUD off,
    /// because otherwise the cursor just looks frozen.
    /// </summary>
    void OnElevatedWindowBlocked() => Ui(() =>
    {
        Toast ??= new ToastForm();
        Toast.ShowNotice(PrivilegeText.ElevationNoticeZh);
    });

    public void Dispose()
    {
        InputInjector.ElevatedWindowBlocked -= OnElevatedWindowBlocked;
        _running = false;
        if (_thread != null && _thread.IsAlive && Thread.CurrentThread != _thread && !_thread.Join(2000))
            Logger.Write("exit: cursor thread did not stop within 2s");
        _commands.Drain(ex => Logger.Write("command failed at exit: " + ex.Message));
        ReleaseButtons();
        try { ApplyRemote(_emergency.ReleaseAndEnd(), "exit"); } catch { }
        _keys.Dispose();
        if (_altHeld) { InputInjector.KeyUp(Vk.Menu); _altHeld = false; }
        _switcherOpen = false;
        InputInjector.ReleaseModifiers();
        _relay?.Dispose();
        Pause.Dispose();
        Hid.Dispose();
        _audio.Dispose();
        PointerLinearity.Restore();
        _actions.Dispose();
        Native.timeEndPeriod(1);
        Keyboard?.Dispose();
        Toast?.Dispose();
    }
}

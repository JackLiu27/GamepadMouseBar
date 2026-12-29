using System.Diagnostics;
using System.Text;
using GamepadMouseBar.Core;

namespace GamepadMouseBar;

internal sealed class Engine : IDisposable
{
    public AppConfig Config { get; }
    public string ConfigPath { get; }
    public FeedbackSounds Sounds { get; } = new();
    public DualSenseHidReader Hid { get; } = new();
    public TouchpadEngine Touchpad { get; } = new();
    public PauseMonitor Pause { get; } = new();
    public KeyboardForm? Keyboard { get; private set; }
    public ToastForm? Toast { get; private set; }

    public bool ManualPaused { get; private set; }
    bool GloballyPaused => ManualPaused || Pause.AutoReason != null;
    public bool IsActive => _mouseModes.AnyActive(GloballyPaused);
    public string StatusText
    {
        get
        {
            if (_mouseModes.AnyOverride) return "Active (Options override)";
            if (ManualPaused) return "Paused manually";
            if (Pause.AutoReason is string reason) return "Auto-paused: " + reason;
            if (_mouseModes.Connected.Count > 0 && !_mouseModes.AnyEnabled) return "Gamepad mode";
            return _mouseModes.Connected.Count > 0 ? "Active" : "No controller";
        }
    }
    public string ConnectedControllers { get; private set; } = "None";
    public event Action? StateChanged;

    readonly Control _ui;
    Thread? _thread;
    volatile bool _running;
    PadSnapshot _pad = new();
    readonly ControllerMouseModes _mouseModes = new();
    readonly TouchOwner _touchOwner = new();
    readonly OptionsGesture _optionsGesture = new();
    readonly List<PadSnapshot> _pads = new();
    readonly List<PadSnapshot> _xinputPads = new();
    readonly List<HidTouchEvent> _touchEvents = new();
    readonly HashSet<string> _rightPaddleDown = new(StringComparer.Ordinal);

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
    IntPtr _fullscreenFallbackHwnd;
    double _fullscreenFallbackAt = -1;
    string? _lastAutoReason;
    double OptionsLongPressSeconds => Math.Max(0.6, Config.OptionsLongPressMs / 1000.0);

    bool _pauseChordArmed;
    double? _pauseChordStart;
    const double PauseChordHold = 0.6;

    bool _fnLWas, _fnRWas, _lpWas, _rpWas, _l3Was, _r3Was;
    bool _fnComboUsed;
    bool _fnSuppress;
    readonly bool[] _fnSlotWas = new bool[4];
    double _extraLast = -10;

    RepeatGate[] _kbDir = { new(), new(), new(), new() };
    int _kbStickH, _kbStickV;
    RepeatGate _kbDelete, _kbSpace;
    bool _kbPrevCross, _kbPrevCircle, _kbPrevL1, _kbPrevL2, _kbPrevR2, _kbPrevOptions, _kbPrevR3;
    bool _kbMouseGuard;
    double _kbMouseGuardUntil;
    volatile bool _keyboardOpen;
    double _kbNavAt;
    const double KeyboardNavInterval = 1.0 / 120;

    string _lastStatus = "";

    public Engine(Control ui, AppConfig config, string configPath)
    {
        _ui = ui;
        Config = config;
        ConfigPath = configPath;
        Sounds.Enabled = config.UiSounds;
        Hid.HapticsAllowed = config.Haptics;
        Touchpad.Preset = config.Preset;
        Touchpad.OnBrowserBack = () => SendBrowserBack("touchpad");
        Touchpad.OnBrowserForward = () => SendBrowserForward("touchpad");
        Touchpad.OnResetVirtualCursor = () => { _virtualCursor = null; _fx = _fy = 0; };
    }

    public void Start()
    {
        Native.timeBeginPeriod(1);
        Pause.Start(Config);
        Hid.Start();
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "GMB-Cursor", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        Logger.Write($"loop started: {StickMath.CursorTickHz:F0}Hz");
    }

    public void ToggleManualPause()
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

    public void SetPreset(TouchpadSensitivityPreset preset)
    {
        Config.TouchpadSensitivity = TouchpadMath.PresetId(preset);
        Touchpad.Preset = preset;
        Config.Save(ConfigPath);
        RaiseState();
    }

    public void SetUiSounds(bool on)
    {
        Config.UiSounds = on;
        Sounds.Enabled = on;
        Config.Save(ConfigPath);
        RaiseState();
    }

    public void SetHaptics(bool on)
    {
        Config.Haptics = on;
        Hid.HapticsAllowed = on;
        Config.Save(ConfigPath);
        RaiseState();
    }

    void PulseClickHaptic()
    {
        if (!IsActive || !Config.Haptics) return;
        Hid.PulseClick();
    }

    public void SetCursorSpeedMultiplier(double multiplier)
    {
        Config.CursorSpeedMultiplier = multiplier;
        Config.Save(ConfigPath);
        Logger.Write("cursor speed multiplier=" + Config.CursorSpeedMultiplier);
        RaiseState();
    }

    public void SetResponseCurve(string curve)
    {
        Config.ResponseCurve = StickMath.NormalizeResponseCurve(curve);
        Config.Save(ConfigPath);
        Logger.Write("response curve=" + Config.ResponseCurve);
        RaiseState();
    }

    public void SetBinding(string which, string action)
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
        Config.Save(ConfigPath);
        RaiseState();
    }

    public void ToggleKeyboardFromMenu() => Ui(() => ToggleKeyboard("menu"));

    void Loop()
    {
        double last = Native.NowSeconds();
        double next = last;
        IntPtr timer = CreateLoopTimer();
        string? lastError = null;
        try
        {
            while (_running)
            {
                double now = Native.NowSeconds();
                double dt = StickMath.ClampDt(now - last);
                last = now;
                try { Tick(now, dt); }
                catch (Exception ex)
                {
                    if (ex.Message != lastError) Logger.Write("tick error: " + ex);
                    lastError = ex.Message;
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

    void ReadPads(double now)
    {
        _pads.Clear();
        _touchEvents.Clear();
        Hid.Poll(_pads, _touchEvents);
        string names = Hid.ConnectedNames;
        if (PadSource.NeedsXInput(_pads))
        {
            _xinputPads.Clear();
            XInputReader.ReadAll(_xinputPads, now);
            if (_xinputPads.Count > 0)
            {
                _pads.Clear();
                _pads.AddRange(_xinputPads);
                _touchEvents.Clear();
                names = _pads.Count == 1 ? "XInput" : "XInput x" + _pads.Count;
            }
        }
        ConnectedControllers = names.Length > 0 ? names : "None";
        _mouseModes.Sync(_pads.Select(p => p.Id).ToList(), now);
    }

    /// <summary>
    /// Merges the pads that drive the mouse. While everything is paused it merges the enabled
    /// ones instead, so their pause shortcuts can still resume.
    /// </summary>
    void MergePads()
    {
        bool paused = GloballyPaused;
        bool anyActive = _mouseModes.AnyActive(paused);
        var pads = _pads.Where(p => anyActive ? _mouseModes.IsActive(p.Id, paused) : _mouseModes.IsEnabled(p.Id)).ToList();
        if (_touchOwner.Update(pads)) Touchpad.Reset();
        _touchEvents.RemoveAll(e => e.DeviceId != _touchOwner.Id);
        _pad = PadMerge.Merge(pads, _touchOwner.Id);
        Hid.RumbleTargets = pads.Select(p => p.Id).ToArray();
    }

    void Tick(double now, double dt)
    {
        ClearOverrideIfGameExited();
        ReadPads(now);
        HandlePerControllerMouseToggles(now);
        MergePads();
        Sounds.Yielded = !IsActive;
        Sounds.Enabled = Config.UiSounds;

        HandlePauseChord(now);
        HandleVoiceTyping(now);
        HandleCreateVoiceHold(now);
        HandleFullscreenFallback(now);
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
        PointerLinearity.Apply();

        if (KeyboardVisible())
        {
            if (now >= _kbNavAt)
            {
                _kbNavAt = now + KeyboardNavInterval;
                Ui(() => HandleKeyboardNav(now));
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
        _smoothLX = StickMath.SmoothStick(_smoothLX, _pad.LeftX, dt);
        _smoothLY = StickMath.SmoothStick(_smoothLY, _pad.LeftY, dt);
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

        Native.GetCursorPos(out var sys);
        var sysP = new Point(sys.X, sys.Y);
        bool cursorIdle = !Touchpad.FingerDown && lx == 0 && ly == 0 && tpOut.Dx == 0 && tpOut.Dy == 0;
        if (_virtualCursor == null
            || (cursorIdle && Dist(sysP, _virtualCursor.Value) > 1.5)
            || Dist(sysP, _virtualCursor.Value) > 60)
        {
            _virtualCursor = sysP;
            _fx = 0;
            _fy = 0;
            _deltaAccX = 0;
            _deltaAccY = 0;
        }
        var p = _virtualCursor.Value;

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
                InputInjector.Tap(Vk.Escape);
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
                var next = ClampToDisplays(new Point(p.X + idx, p.Y + idy));
                int adx = next.X - p.X;
                int ady = next.Y - p.Y;
                if (adx != 0 || ady != 0)
                    InputInjector.MouseMoveRelative(adx, ady);
                _virtualCursor = next;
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
        _rightPaddleDown.IntersectWith(live);
        bool paddleToggles = Config.EdgeRightPaddle is PadActions.ToggleMode or PadActions.TogglePause;

        foreach (var pad in _pads)
        {
            bool pressed = pad.RightPaddle && _rightPaddleDown.Add(pad.Id);
            if (!pad.RightPaddle) _rightPaddleDown.Remove(pad.Id);
            if (pressed && paddleToggles) ToggleControllerMouseMode(pad.Id, "right-paddle");

            // Create + Options is the pause chord, and Options is Return on the on-screen keyboard.
            bool blocked = pad.Create || KeyboardVisible();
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
        if (on) Hid.PulseMouseOn(id);
        else Hid.PulseGamepadMode(id);
        Logger.Write("controller mouse mode " + id + " -> " + on + " via " + source);
        RaiseState();
    }

    void HandlePauseChord(double now)
    {
        bool both = _pad.Create && _pad.Options;
        if (!both)
        {
            _pauseChordStart = null;
            _pauseChordArmed = false;
            return;
        }
        _createCanceled = true;
        _pauseChordStart ??= now;
        if (!_pauseChordArmed && now - _pauseChordStart.Value >= PauseChordHold)
        {
            _pauseChordArmed = true;
            ToggleManualPause();
        }
    }

    void HandleKeyboardToggle(double now)
    {
        bool down = _pad.Triangle;
        bool was = _yWasDown;
        _yWasDown = down;
        if (!down || was) return;
        if (!IsActive && !ManualPaused) { /* still allow? Mac requires isActive */ }
        if (!IsActive) return;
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
        // Fn is a combo modifier. Fire the standalone FnL / FnR binding only on release
        // if no Fn + key shortcut ran while it was held.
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
        if (!AppLauncher.LaunchOrActivate(path, out var name)) return;
        Hid.PulseThock();
        Ui(() =>
        {
            Toast ??= new ToastForm();
            Toast.ShowApp(name);
        });
    }

    public void SetFnShortcut(string slot, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) Config.FnShortcuts.Remove(slot);
        else Config.FnShortcuts[slot] = path.Trim();
        Config.Normalize();
        Config.Save(ConfigPath);
        Logger.Write("fn shortcut " + slot + " = " + (Config.FnShortcuts.TryGetValue(slot, out var saved) ? saved : "(cleared)"));
        RaiseState();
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
            ToggleManualPause();
            bool on = IsActive;
            ModeChime.Play(on);
            ShowToast(on);
            if (on) Hid.PulseMouseOn(Hid.RumbleTargets);
            else Hid.PulseGamepadMode(Hid.RumbleTargets);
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
            case PadActions.ShowDesktop: InputInjector.Chord(Vk.LWin, 0x44); break;
            case PadActions.PlayPause: InputInjector.Tap(Vk.MediaPlayPause); break;
            case PadActions.Minimize: MinimizeForeground(); break;
            case PadActions.WindowSwitcher: OpenSwitcher(); break;
            case PadActions.Fullscreen: ToggleForegroundFullscreen(); break;
            case PadActions.VolumeUp: InputInjector.Tap(Vk.VolumeUp); break;
            case PadActions.VolumeDown: InputInjector.Tap(Vk.VolumeDown); break;
        }
    }

    void HandleCursorDpad(double now)
    {
        bool up = _pad.DpadUp, down = _pad.DpadDown, left = _pad.DpadLeft, right = _pad.DpadRight;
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
                if (_dpadUp.Update(up, now, 0.36, 0.11)) { InputInjector.Tap(Vk.Up); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadDown.Update(down, now, 0.36, 0.11)) { InputInjector.Tap(Vk.Down); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadLeft.Update(left, now, 0.34, 0.09)) { InputInjector.Tap(Vk.Left); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadRight.Update(right, now, 0.34, 0.09)) { InputInjector.Tap(Vk.Right); Sounds.Play(FeedbackKind.Tick); }
                break;
            case DpadMode.FullscreenVideo:
                if (_dpadUp.Update(up, now, 0.34, 0.09)) { InputInjector.Tap(Vk.VolumeUp); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadDown.Update(down, now, 0.34, 0.09)) { InputInjector.Tap(Vk.VolumeDown); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadLeft.Update(left, now, 0.36, 0.12)) { InputInjector.Tap(Vk.Left); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadRight.Update(right, now, 0.36, 0.12)) { InputInjector.Tap(Vk.Right); Sounds.Play(FeedbackKind.Tick); }
                break;
            default:
                if (_dpadUp.Update(up, now, 0.36, 0.11)) { InputInjector.Tap(Vk.Prior); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadDown.Update(down, now, 0.36, 0.11)) { InputInjector.Tap(Vk.Next); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadLeft.Update(left, now, 0.34, 0.09)) { InputInjector.Tap(Vk.VolumeDown); Sounds.Play(FeedbackKind.Tick); }
                if (_dpadRight.Update(right, now, 0.34, 0.09)) { InputInjector.Tap(Vk.VolumeUp); Sounds.Play(FeedbackKind.Tick); }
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
                InputInjector.Chord(Vk.LWin, 0x44);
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
                InputInjector.Tap(Vk.MediaPlayPause);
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
                Sounds.Play(FeedbackKind.Confirm);
            }
            _createDownAt = null; _createLongFired = false; _createCanceled = false;
        }
        _createWas = _pad.Create;
    }

    void ClearOverrideIfGameExited()
    {
        string? reason = Pause.AutoReason;
        if (_lastAutoReason != null && reason == null && !ManualPaused && _mouseModes.AnyOverride)
        {
            _mouseModes.ClearOverrides();
            Logger.Write("cleared Options override after game exit");
            RaiseState();
        }
        _lastAutoReason = reason;
    }

    void ShowToast(bool mouseOn)
    {
        Ui(() =>
        {
            Toast ??= new ToastForm();
            Toast.ShowMode(mouseOn);
        });
    }

    void HandleKeyboardNav(double now)
    {
        var kb = Keyboard;
        if (kb == null || !kb.Visible || kb.Rows.Count == 0) return;

        _kbStickH = StickMath.Hysteresis(_pad.LeftX, _kbStickH);
        _kbStickV = StickMath.Hysteresis(_pad.LeftY, _kbStickV);
        bool left = _pad.DpadLeft || _kbStickH == -1;
        bool right = _pad.DpadRight || _kbStickH == 1;
        bool up = _pad.DpadUp || _kbStickV == 1;
        bool down = _pad.DpadDown || _kbStickV == -1;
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

        if (_pad.Cross && !_kbPrevCross)
        {
            var cap = kb.Rows[kb.SelRow][kb.SelCol];
            kb.Pulse(cap);
            KeyTapped(cap);
            Sounds.Play(FeedbackKind.Click);
        }
        _kbPrevCross = _pad.Cross;

        if (_kbDelete.Update(_pad.Square, now, 0.38, 0.07))
        {
            kb.Pulse(kb.CapNamed("delete"));
            InputInjector.Tap(Vk.Back);
            Sounds.Play(FeedbackKind.Click);
        }
        if (_kbSpace.Update(_pad.R1, now, 0.38, 0.09))
        {
            kb.Pulse(kb.CapNamed("space"));
            SendKeyboardKey(Vk.Space);
            kb.ConsumeOneShot();
            Sounds.Play(FeedbackKind.Click);
        }
        if (_pad.L1 && !_kbPrevL1) { kb.ToggleShift(); kb.Pulse(kb.ShiftKey); Sounds.Play(FeedbackKind.Tick); }
        _kbPrevL1 = _pad.L1;
        if (_pad.LeftTrigger > 0.5 && !_kbPrevL2)
        {
            if (kb.LangKey != null) kb.Flash(kb.LangKey);
            InputInjector.Chord(Vk.LWin, Vk.Space);
            Sounds.Play(FeedbackKind.Tick);
        }
        _kbPrevL2 = _pad.LeftTrigger > 0.5;
        bool r2 = _pad.RightTrigger > 0.5;
        if ((r2 && !_kbPrevR2) || (_pad.Options && !_kbPrevOptions))
        {
            kb.Pulse(kb.CapNamed("return"));
            SendKeyboardKey(Vk.Return);
            kb.ConsumeOneShot();
            Sounds.Play(FeedbackKind.Confirm);
        }
        _kbPrevR2 = r2; _kbPrevOptions = _pad.Options;
        if (_pad.R3 && !_kbPrevR3) { kb.Flip(); Sounds.Play(FeedbackKind.Tick); }
        _kbPrevR3 = _pad.R3;
        if (_pad.Circle && !_kbPrevCircle)
        {
            _kbPrevCircle = true;
            HideKeyboard("○/B");
            return;
        }
        _kbPrevCircle = _pad.Circle;
    }

    void ToggleKeyboard(string source)
    {
        if (KeyboardVisible()) HideKeyboard(source);
        else ShowKeyboard(source);
    }

    void ShowKeyboard(string source)
    {
        try
        {
            if (!IsActive && source != "menu") return;
            Keyboard ??= CreateKeyboard();
            Keyboard.ResetModifiers();
            Native.GetCursorPos(out var pt);
            Keyboard.ApplyLayoutForPoint(new Point(pt.X, pt.Y));
            if (!Keyboard.UserMoved) Keyboard.PlaceForAnchor(new Point(pt.X, pt.Y));
            if (!Keyboard.HasSelection) { Keyboard.SelectKey(2, 5, false); Keyboard.HasSelection = true; }
            else Keyboard.SelectKey(Keyboard.SelRow, Keyboard.SelCol, false);
            ResetKbNav();
            ReleaseButtons();
            _kbMouseGuard = false;
            Keyboard.ShowNoActivate();
            _keyboardOpen = true;
            Sounds.Play(FeedbackKind.ModeChange);
            Logger.Write("keyboard shown (" + source + ")");
            RaiseState();
        }
        catch (Exception ex)
        {
            Logger.Write("keyboard show failed: " + ex);
        }
    }

    KeyboardForm CreateKeyboard()
    {
        var kb = new KeyboardForm();
        kb.KeyActivated += KeyTapped;
        return kb;
    }

    void HideKeyboard(string reason)
    {
        if (Keyboard == null || (!_keyboardOpen && !Keyboard.Visible)) return;
        Keyboard.ResetModifiers();
        Keyboard.Hide();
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

    void ResetKbNav()
    {
        _kbDir = new RepeatGate[] { new(), new(), new(), new() };
        _kbStickH = _kbStickV = 0;
        _kbDelete = new RepeatGate();
        _kbSpace = new RepeatGate();
        _kbPrevCross = _pad.Cross; _kbPrevCircle = _pad.Circle; _kbPrevL1 = _pad.L1;
        _kbPrevL2 = _pad.LeftTrigger > 0.5; _kbPrevR2 = _pad.RightTrigger > 0.5;
        _kbPrevOptions = _pad.Options; _kbPrevR3 = _pad.R3;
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
            InputInjector.KeyDown(Vk.Tab);
            Thread.Sleep(8);
            InputInjector.KeyUp(Vk.Tab);
            return;
        }
        InputInjector.KeyDown(Vk.Menu);
        _altHeld = true;
        Thread.Sleep(4);
        InputInjector.KeyDown(Vk.Tab);
        Thread.Sleep(8);
        InputInjector.KeyUp(Vk.Tab);
        _switcherOpen = true;
        Logger.Write("switcher: Alt+Tab (R1)");
    }

    void ReleaseAlt()
    {
        if (!_altHeld) return;
        InputInjector.KeyUp(Vk.Menu);
        _altHeld = false;
    }

    void MinimizeForeground()
    {
        IntPtr hwnd = Native.GetForegroundWindow();
        if (hwnd != IntPtr.Zero) Native.ShowWindow(hwnd, 6); // SW_MINIMIZE
        else InputInjector.Chord(Vk.LWin, Vk.Down);
        Logger.Write("minimize (L1)");
    }

    void CloseTabOrWindow()
    {
        string proc = Pause.ForegroundProcess;
        if (IsBrowser(proc))
        {
            InputInjector.Chord(Vk.Control, 0x57);
            Logger.Write("close tab: Ctrl+W (Create short) front=" + proc);
        }
        else if (!IsProtectedCloseTarget(proc))
        {
            InputInjector.Chord(Vk.Menu, 0x73); // Alt+F4
            Logger.Write("close window: Alt+F4 (Create short) front=" + proc);
        }
    }

    void QuitForegroundApp()
    {
        string proc = Pause.ForegroundProcess;
        if (IsProtectedQuitTarget(proc))
        {
            Logger.Write("quit app skipped (Create long) front=" + proc);
            return;
        }
        InputInjector.Chord(Vk.Menu, 0x73); // Alt+F4
        Logger.Write("quit app: Alt+F4 (Create long) front=" + proc);
    }

    static bool IsBrowser(string proc) =>
        proc is "chrome" or "msedge" or "firefox" or "brave" or "opera" or "vivaldi" or "chromium";

    static bool IsProtectedCloseTarget(string proc) =>
        string.Equals(proc, "GamepadMouseBar", StringComparison.OrdinalIgnoreCase);

    static bool IsProtectedQuitTarget(string proc) =>
        string.Equals(proc, "explorer", StringComparison.OrdinalIgnoreCase)
        || string.Equals(proc, "GamepadMouseBar", StringComparison.OrdinalIgnoreCase)
        || string.IsNullOrEmpty(proc);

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
        if (!IsActive)
        {
            startedSession = false;
            return;
        }
        if (rising)
        {
            if (_voiceTypingActive)
            {
                TriggerVoiceTyping(source + "-stop", force: true);
                startedSession = false;
            }
            else
            {
                TriggerVoiceTyping(source + "-start", force: true);
                startedSession = _voiceTypingActive;
                downAt = now;
            }
        }
        else if (falling && startedSession)
        {
            startedSession = false;
            if (now - downAt >= 0.35 && _voiceTypingActive)
                TriggerVoiceTyping(source + "-ptt", force: true);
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
    bool _lpPttStarted, _micPttStarted;
    double _lpPttDownAt, _micPttDownAt;

    void TriggerVoiceTyping(string source, bool force = false)
    {
        if (!IsActive) return;
        double now = Native.NowSeconds();
        if (!force && now - _voiceLast < VoiceDebounce) return;
        _voiceLast = now;
        // Win+H is the system Voice Typing toggle: first press starts, second press stops.
        InputInjector.ReleaseModifiers();
        InputInjector.Chord(Vk.LWin, 0x48);
        _voiceTypingActive = !_voiceTypingActive;
        Hid.PulseThock();
        Logger.Write("voice typing: Win+H (" + source + ") active=" + _voiceTypingActive);
        Ui(() =>
        {
            Toast ??= new ToastForm();
            Toast.ShowVoice();
        });
    }

    void ToggleForegroundFullscreen()
    {
        if (!IsActive) return;
        IntPtr hwnd = Native.GetForegroundWindow();
        if (!Fullscreen.IsWindowFullscreen(hwnd))
        {
            InputInjector.Tap(Vk.F11);
            _fullscreenFallbackAt = -1;
            Logger.Write("fullscreen enter: F11");
            return;
        }

        InputInjector.Tap(Vk.Escape);
        Logger.Write("fullscreen exit: Esc");
        _fullscreenFallbackHwnd = hwnd;
        _fullscreenFallbackAt = Native.NowSeconds() + 0.15;
    }

    void HandleFullscreenFallback(double now)
    {
        if (_fullscreenFallbackAt < 0 || now < _fullscreenFallbackAt) return;
        _fullscreenFallbackAt = -1;
        if (!IsActive) return;
        IntPtr hwnd = _fullscreenFallbackHwnd;
        if (hwnd != IntPtr.Zero && Native.IsWindow(hwnd) && Fullscreen.IsWindowFullscreen(hwnd))
        {
            InputInjector.Tap(Vk.F11);
            Logger.Write("fullscreen exit fallback: F11");
        }
    }

    void SendBrowserBack(string source)
    {
        InputInjector.Chord(Vk.Menu, Vk.Left);
        Sounds.Play(FeedbackKind.Click);
        Logger.Write("browser back (" + source + ")");
    }

    void SendBrowserForward(string source)
    {
        InputInjector.Chord(Vk.Menu, Vk.Right);
        Sounds.Play(FeedbackKind.Click);
        Logger.Write("browser forward (" + source + ")");
    }

    void EnterPaused(string reason)
    {
        ReleaseButtons();
        ReleaseAlt();
        _switcherOpen = false;
        Ui(() => { if (KeyboardVisible()) HideKeyboard(reason); });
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

    void NotifyStatus()
    {
        string s = StatusText + "|" + ConnectedControllers + "|" + IsActive;
        if (s == _lastStatus) return;
        _lastStatus = s;
        RaiseState();
    }

    void RaiseState() => Ui(() => StateChanged?.Invoke());

    void Ui(Action a)
    {
        try
        {
            if (_ui.IsHandleCreated && _ui.InvokeRequired) _ui.BeginInvoke(a);
            else a();
        }
        catch { /* shutting down */ }
    }

    public void Dispose()
    {
        _running = false;
        ReleaseButtons();
        ReleaseAlt();
        InputInjector.ReleaseModifiers();
        Pause.Dispose();
        Hid.Dispose();
        PointerLinearity.Restore();
        Native.timeEndPeriod(1);
        Ui(() => { Keyboard?.Dispose(); Toast?.Dispose(); });
    }
}

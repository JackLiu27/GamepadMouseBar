namespace GamepadMouseBar.Core;

public enum TouchpadAxisLock { Undecided, Vertical, Horizontal }

public struct TouchpadSample
{
    public double X, Y, Time;
    public bool NewContact;
}

public struct TouchpadOutput
{
    public double Dx, Dy;
    public bool LeftButtonDown, RightButtonDown;
    public bool TapLeftClick, TapRightClick;
    public int ScrollY;
}

/// <summary>
/// DualSense touchpad gesture engine ported 1:1 from macOS v1.2.0 touchpad.swift.
/// Scroll is returned as pixel deltas instead of posting CGEvents.
/// </summary>
public sealed class TouchpadEngine
{
    const double MinScrollStep = 0.0008;

    public TouchpadSensitivityPreset Preset = TouchpadSensitivityPreset.Fine;

    readonly List<TouchpadSample> _primarySamples = new();
    bool _p1Active, _p2Active;
    int _p1ZeroTicks, _p2ZeroTicks;
    double _p1LastX, _p1LastY, _p2LastX, _p2LastY;
    bool _p1HasAnchor, _p2HasAnchor;
    double _lastSampleTime;

    double _p1StartX, _p1StartY;
    bool _p1MoveUnlocked;

    double _clickFreezeUntil;
    bool _clickDragUnlocked;
    double _clickOriginX, _clickOriginY;
    bool _hasClickOrigin;

    bool _gestureActive;
    double _gestureStartTime;
    int _gestureMaxFingers;
    double _gestureTravel1Mm, _gestureTravel2Mm;
    bool _gestureHadPhysicalClick, _gestureHadScrollOrSwipe;

    bool _physicalBtnWasDown, _physicalClickIsRight;

    bool _twoFingerAnchored;
    double _lastMidX, _lastMidY, _lastMidTime, _twoFingerSumX, _twoFingerSumY;
    TouchpadAxisLock _axisLock;
    bool _twoFingerSwipeFired;

    double _scrollVelY, _inertiaVelY, _tpScrollAccY;
    bool _wasVerticalScrolling;

    readonly bool[] _hidSlotActive = { false, false };
    readonly int[] _hidSlotID = { -1, -1 };
    readonly double[] _hidSlotX = { 0, 0 };
    readonly double[] _hidSlotY = { 0, 0 };
    int _hidFingerSlot = -1;
    bool _hidWasLive;
    readonly List<TouchpadOutput> _hidPendingTaps = new();

    public Action? OnBrowserBack;
    public Action? OnBrowserForward;
    public Action? OnResetVirtualCursor;

    public bool FingerDown => _p1Active;
    public double InertiaVelY { get => _inertiaVelY; set => _inertiaVelY = value; }
    public double ScrollAccY { get => _tpScrollAccY; set => _tpScrollAccY = value; }

    public void StopMomentum()
    {
        _inertiaVelY = 0;
        _tpScrollAccY = 0;
    }

    public void Reset()
    {
        _p1Active = _p2Active = false;
        _p1ZeroTicks = _p2ZeroTicks = 0;
        _p1HasAnchor = _p2HasAnchor = false;
        ResetMotionPipeline();
        _gestureActive = false;
        _gestureMaxFingers = 0;
        _gestureTravel1Mm = _gestureTravel2Mm = 0;
        _gestureHadPhysicalClick = _gestureHadScrollOrSwipe = false;
        _physicalBtnWasDown = _physicalClickIsRight = false;
        _p1MoveUnlocked = false;
        _p1StartX = _p1StartY = 0;
        _clickFreezeUntil = 0;
        _clickDragUnlocked = false;
        _hasClickOrigin = false;
        _twoFingerAnchored = false;
        _twoFingerSumX = _twoFingerSumY = 0;
        _axisLock = TouchpadAxisLock.Undecided;
        _twoFingerSwipeFired = false;
        _scrollVelY = _inertiaVelY = _tpScrollAccY = 0;
        _wasVerticalScrolling = false;
        // Events are discarded while the engine is idle, so a remembered contact could be stale
        // and turn the next one-finger touch into a two-finger gesture.
        _hidSlotActive[0] = _hidSlotActive[1] = false;
        _hidFingerSlot = -1;
        _hidPendingTaps.Clear();
    }

    void ResetMotionPipeline()
    {
        _primarySamples.Clear();
        _p1MoveUnlocked = false;
    }

    public TouchpadOutput Process(
        double now, double dt, bool hidLive, IReadOnlyList<HidTouchEvent> hidEvents,
        bool btnDown, double raw1X, double raw1Y, double raw2X, double raw2Y, bool dualSensePresent)
    {
        var output = new TouchpadOutput();
        if (!dualSensePresent)
        {
            if (_gestureActive || _inertiaVelY != 0 || _physicalBtnWasDown || _primarySamples.Count > 0)
                Reset();
            return output;
        }

        if (hidLive != _hidWasLive)
        {
            _hidWasLive = hidLive;
            Reset();
        }

        var nonZeroSamples = new List<TouchpadSample>();
        bool raw1NowDown = raw1X != 0.0 || raw1Y != 0.0;
        bool raw2Touch = raw2X != 0.0 || raw2Y != 0.0;

        if (hidLive)
        {
            var batch = new List<TouchpadSample>();
            foreach (var e in hidEvents)
            {
                int sl = e.Slot;
                bool wasActive = _hidSlotActive[sl];
                bool isNewContact = e.Active && (!wasActive || e.TouchId != _hidSlotID[sl]);
                _hidSlotActive[sl] = e.Active;
                if (e.Active)
                {
                    _hidSlotID[sl] = e.TouchId;
                    _hidSlotX[sl] = e.X;
                    _hidSlotY[sl] = e.Y;
                }
                var activeSlots = ActiveSlots();

                if (_hidFingerSlot == sl && (!e.Active || isNewContact))
                    HidEndCursorFinger(e.Time, btnDown);

                if (activeSlots.Count >= 2)
                {
                    if (_hidFingerSlot >= 0) { _hidFingerSlot = -1; _p1HasAnchor = false; }
                    batch.Clear();
                    if (!_gestureActive)
                    {
                        _gestureActive = true;
                        _gestureStartTime = e.Time;
                        _gestureMaxFingers = 2;
                        _gestureTravel1Mm = _gestureTravel2Mm = 0;
                        _gestureHadPhysicalClick = btnDown;
                        _gestureHadScrollOrSwipe = false;
                    }
                    _gestureMaxFingers = Math.Max(_gestureMaxFingers, 2);
                    _inertiaVelY = 0;
                    _tpScrollAccY = 0;
                    continue;
                }

                if (e.Active && _hidFingerSlot < 0 && activeSlots.Count == 1 && !(_gestureActive && _gestureMaxFingers >= 2))
                {
                    int fs = activeSlots[0];
                    _hidFingerSlot = fs;
                    batch.Add(new TouchpadSample { X = _hidSlotX[fs], Y = _hidSlotY[fs], Time = e.Time, NewContact = true });
                    if (!_gestureActive)
                    {
                        _gestureActive = true;
                        _gestureStartTime = e.Time;
                        _gestureMaxFingers = 1;
                        _gestureTravel1Mm = _gestureTravel2Mm = 0;
                        _gestureHadPhysicalClick = btnDown;
                        _gestureHadScrollOrSwipe = false;
                        _scrollVelY = 0;
                        _wasVerticalScrolling = false;
                        OnResetVirtualCursor?.Invoke();
                    }
                    _inertiaVelY = 0;
                    _tpScrollAccY = 0;
                }
                else if (e.Active && _hidFingerSlot == sl && !isNewContact)
                {
                    batch.Add(new TouchpadSample { X = e.X, Y = e.Y, Time = e.Time });
                }
            }

            nonZeroSamples = batch;
            var slots = ActiveSlots();
            _p1Active = slots.Count >= 1;
            _p2Active = slots.Count >= 2;
            raw1NowDown = _hidFingerSlot >= 0;
            if (slots.Count >= 1) { raw1X = _hidSlotX[slots[0]]; raw1Y = _hidSlotY[slots[0]]; }
            if (raw1NowDown) { raw1X = _hidSlotX[_hidFingerSlot]; raw1Y = _hidSlotY[_hidFingerSlot]; }
            raw2Touch = slots.Count >= 2;
            if (raw2Touch) { raw2X = _hidSlotX[slots[1]]; raw2Y = _hidSlotY[slots[1]]; }
            if (slots.Count == 0) { _p1HasAnchor = false; _p2HasAnchor = false; }
        }
        else
        {
            bool raw1Touch = raw1NowDown || nonZeroSamples.Count > 0;
            if (raw1Touch) { _p1Active = true; _p1ZeroTicks = 0; }
            else if (_p1Active)
            {
                _p1ZeroTicks++;
                if (_p1ZeroTicks >= 2) { _p1Active = false; _p1HasAnchor = false; _p1ZeroTicks = 0; }
            }
            if (raw2Touch) { _p2Active = true; _p2ZeroTicks = 0; }
            else if (_p2Active)
            {
                _p2ZeroTicks++;
                if (_p2ZeroTicks >= 2) { _p2Active = false; _p2HasAnchor = false; _p2ZeroTicks = 0; }
            }
        }

        int fingerCount = (_p1Active ? 1 : 0) + (_p2Active ? 1 : 0);
        if (fingerCount > 0 && _inertiaVelY != 0)
        {
            _inertiaVelY = 0;
            _tpScrollAccY = 0;
        }

        if (btnDown && !_physicalBtnWasDown)
        {
            _physicalClickIsRight = fingerCount >= 2;
            _gestureHadPhysicalClick = true;
            _inertiaVelY = 0;
            _tpScrollAccY = 0;
            _clickFreezeUntil = now + 0.12;
            _clickDragUnlocked = false;
            _hasClickOrigin = false;
        }
        if (!btnDown && _physicalBtnWasDown)
        {
            _physicalClickIsRight = false;
            _clickFreezeUntil = now + 0.075;
            _clickDragUnlocked = false;
            _hasClickOrigin = false;
            _p1HasAnchor = false;
        }
        _physicalBtnWasDown = btnDown;

        if (btnDown)
        {
            if (_physicalClickIsRight) output.RightButtonDown = true;
            else output.LeftButtonDown = true;
        }

        if (fingerCount > 0 && !_gestureActive)
        {
            _gestureActive = true;
            _gestureStartTime = now;
            _gestureMaxFingers = fingerCount;
            _gestureTravel1Mm = _gestureTravel2Mm = 0;
            _gestureHadPhysicalClick = btnDown;
            _gestureHadScrollOrSwipe = false;
            ResetMotionPipeline();
            _lastSampleTime = now;
            _scrollVelY = 0;
            _wasVerticalScrolling = false;
            OnResetVirtualCursor?.Invoke();
        }
        else if (fingerCount > 0)
        {
            if (fingerCount > _gestureMaxFingers) _gestureMaxFingers = fingerCount;
            if (btnDown) _gestureHadPhysicalClick = true;
        }

        if (raw2Touch)
        {
            if (_p2HasAnchor)
            {
                double dxMm = (raw2X - _p2LastX) * TouchpadMath.HalfWidthMm;
                double dyMm = (raw2Y - _p2LastY) * TouchpadMath.HalfHeightMm;
                double distMm = Math.Sqrt(dxMm * dxMm + dyMm * dyMm);
                if (distMm <= 10.0) _gestureTravel2Mm += distMm;
            }
            _p2LastX = raw2X; _p2LastY = raw2Y; _p2HasAnchor = true;
        }

        if (_p1Active && _p2Active)
        {
            if (raw1NowDown)
            {
                if (_p1HasAnchor)
                {
                    double dxMm = (raw1X - _p1LastX) * TouchpadMath.HalfWidthMm;
                    double dyMm = (raw1Y - _p1LastY) * TouchpadMath.HalfHeightMm;
                    double distMm = Math.Sqrt(dxMm * dxMm + dyMm * dyMm);
                    if (distMm <= 10.0) _gestureTravel1Mm += distMm;
                }
                _p1LastX = raw1X; _p1LastY = raw1Y; _p1HasAnchor = true;
            }

            if (raw1NowDown && raw2Touch)
            {
                double midX = 0.5 * (raw1X + raw2X);
                double midY = 0.5 * (raw1Y + raw2Y);
                if (!_twoFingerAnchored)
                {
                    _twoFingerAnchored = true;
                    _lastMidX = midX; _lastMidY = midY; _lastMidTime = now;
                    _twoFingerSumX = _twoFingerSumY = 0;
                    _axisLock = TouchpadAxisLock.Undecided;
                    _twoFingerSwipeFired = false;
                    _scrollVelY = 0;
                }
                else
                {
                    double mdx = midX - _lastMidX;
                    double mdy = (midY - _lastMidY) * TouchpadMath.AspectY;
                    double mdist = Math.Sqrt(mdx * mdx + mdy * mdy);
                    // Reports arrive slower than ticks, so velocity is measured from the last
                    // movement. Smaller moves stay pending against the old anchor.
                    double moveDt = Math.Clamp(now - _lastMidTime, 0.004, StickMath.MaxDt);
                    if (mdist < MinScrollStep)
                        _scrollVelY *= Math.Pow(0.001, dt);
                    else
                    {
                        _lastMidX = midX; _lastMidY = midY; _lastMidTime = now;
                    }
                    if (mdist >= MinScrollStep && mdist <= 0.35)
                    {
                        _twoFingerSumX += mdx;
                        _twoFingerSumY += mdy;
                        if (_axisLock == TouchpadAxisLock.Undecided)
                        {
                            double ax = Math.Abs(_twoFingerSumX);
                            double ay = Math.Abs(_twoFingerSumY);
                            double total = Math.Sqrt(ax * ax + ay * ay);
                            if (total >= 0.025)
                            {
                                if (ax > ay * 1.4) _axisLock = TouchpadAxisLock.Horizontal;
                                else if (ay >= ax * 1.15 || total >= 0.045)
                                    _axisLock = ay >= ax ? TouchpadAxisLock.Vertical : TouchpadAxisLock.Horizontal;
                            }
                        }

                        switch (_axisLock)
                        {
                            case TouchpadAxisLock.Vertical:
                                _gestureHadScrollOrSwipe = true;
                                _wasVerticalScrolling = true;
                                if (Math.Abs(mdy) >= MinScrollStep)
                                {
                                    double speed = Math.Abs(mdy) / moveDt;
                                    double boost = 1.0 + Math.Min(0.55, speed * 0.22);
                                    double px = -mdy * 920.0 * boost;
                                    double instVel = px / moveDt;
                                    _scrollVelY = 0.38 * instVel + 0.62 * _scrollVelY;
                                    _tpScrollAccY += px;
                                    int sy = (int)Math.Truncate(_tpScrollAccY);
                                    if (sy != 0)
                                    {
                                        _tpScrollAccY -= sy;
                                        output.ScrollY += sy;
                                    }
                                }
                                else
                                {
                                    _scrollVelY *= Math.Pow(0.001, dt);
                                }
                                break;
                            case TouchpadAxisLock.Horizontal:
                                _gestureHadScrollOrSwipe = true;
                                if (!_twoFingerSwipeFired && Math.Abs(_twoFingerSumX) >= 0.18)
                                {
                                    _twoFingerSwipeFired = true;
                                    if (_twoFingerSumX > 0) OnBrowserBack?.Invoke();
                                    else OnBrowserForward?.Invoke();
                                }
                                break;
                        }
                    }
                }
            }
            ResetMotionPipeline();
            FlushPendingTaps(ref output);
            return output;
        }

        if (_twoFingerAnchored)
        {
            _twoFingerAnchored = false;
            if (_wasVerticalScrolling && Math.Abs(_scrollVelY) > 120.0)
                _inertiaVelY = Math.Clamp(_scrollVelY, -4200.0, 4200.0);
            _scrollVelY = 0;
            _wasVerticalScrolling = false;
        }

        if (_gestureMaxFingers == 1 && ((fingerCount == 1 && _p1Active) || (hidLive && fingerCount == 0 && nonZeroSamples.Count > 0)))
        {
            var batch = nonZeroSamples;
            if (batch.Count == 0 && raw1NowDown && fingerCount == 1)
            {
                if (!_p1HasAnchor || raw1X != _p1LastX || raw1Y != _p1LastY)
                    batch.Add(new TouchpadSample { X = raw1X, Y = raw1Y, Time = now });
            }

            double presetScale = TouchpadMath.Scale(Preset);
            foreach (var s in batch)
            {
                if (s.NewContact || !_p1HasAnchor)
                {
                    _p1LastX = s.X; _p1LastY = s.Y; _p1HasAnchor = true; _lastSampleTime = s.Time;
                    _p1StartX = s.X; _p1StartY = s.Y; _p1MoveUnlocked = false;
                    if (btnDown && !_hasClickOrigin)
                    {
                        _clickOriginX = s.X; _clickOriginY = s.Y; _hasClickOrigin = true;
                    }
                    continue;
                }

                if (btnDown)
                {
                    if (!_hasClickOrigin)
                    {
                        _clickOriginX = s.X; _clickOriginY = s.Y; _hasClickOrigin = true;
                        _p1LastX = s.X; _p1LastY = s.Y; _lastSampleTime = s.Time;
                        continue;
                    }
                    if (!_clickDragUnlocked)
                    {
                        double dragMm = Math.Sqrt(
                            Math.Pow((s.X - _clickOriginX) * TouchpadMath.HalfWidthMm, 2) +
                            Math.Pow((s.Y - _clickOriginY) * TouchpadMath.HalfHeightMm, 2));
                        if (dragMm < 1.6 || (now < _clickFreezeUntil && dragMm < 2.2))
                        {
                            _p1LastX = s.X; _p1LastY = s.Y; _lastSampleTime = s.Time;
                            continue;
                        }
                        _clickDragUnlocked = true;
                        _p1MoveUnlocked = true;
                        _p1LastX = s.X; _p1LastY = s.Y; _lastSampleTime = s.Time;
                        continue;
                    }
                }
                else if (now < _clickFreezeUntil)
                {
                    _p1LastX = s.X; _p1LastY = s.Y; _lastSampleTime = s.Time;
                    continue;
                }

                if (!_p1MoveUnlocked)
                {
                    double fromStartMm = Math.Sqrt(
                        Math.Pow((s.X - _p1StartX) * TouchpadMath.HalfWidthMm, 2) +
                        Math.Pow((s.Y - _p1StartY) * TouchpadMath.HalfHeightMm, 2));
                    _gestureTravel1Mm = Math.Max(_gestureTravel1Mm, fromStartMm);
                    if (fromStartMm < TouchpadMath.TouchdownDeadzoneMm)
                    {
                        _p1LastX = s.X; _p1LastY = s.Y; _lastSampleTime = s.Time;
                        continue;
                    }
                    _p1MoveUnlocked = true;
                    _p1LastX = s.X; _p1LastY = s.Y; _lastSampleTime = s.Time;
                    continue;
                }

                double dxMm = (s.X - _p1LastX) * TouchpadMath.HalfWidthMm;
                double dyMm = -(s.Y - _p1LastY) * TouchpadMath.HalfHeightMm;
                double distMm = Math.Sqrt(dxMm * dxMm + dyMm * dyMm);
                double gapSinceLast = s.Time - _lastSampleTime;
                if (distMm > 10.0 || (distMm > 3.0 && gapSinceLast > 0.03))
                {
                    _p1LastX = s.X; _p1LastY = s.Y; _lastSampleTime = s.Time;
                    continue;
                }

                _p1LastX = s.X; _p1LastY = s.Y;
                _gestureTravel1Mm += distMm;
                double sensorDt = Math.Clamp(s.Time - _lastSampleTime, 0.004, 0.04);
                _lastSampleTime = s.Time;
                if (distMm >= 0.015)
                {
                    double speedMmPerSec = distMm / sensorDt;
                    double gain = TouchpadMath.GainPxPerMm(speedMmPerSec) * presetScale;
                    output.Dx += dxMm * gain;
                    output.Dy += dyMm * gain;
                }
            }
        }

        if (fingerCount == 0)
        {
            if (_gestureActive)
            {
                double dur = now - _gestureStartTime;
                if (!_gestureHadPhysicalClick && !_gestureHadScrollOrSwipe)
                {
                    if (_gestureMaxFingers == 1 && dur < 0.20 && _gestureTravel1Mm < 1.3)
                        output.TapLeftClick = true;
                    else if (_gestureMaxFingers == 2 && dur < 0.24 && _gestureTravel1Mm < 1.6 && _gestureTravel2Mm < 1.6)
                        output.TapRightClick = true;
                }
                _gestureActive = false;
                _gestureMaxFingers = 0;
                _gestureTravel1Mm = _gestureTravel2Mm = 0;
                _gestureHadPhysicalClick = _gestureHadScrollOrSwipe = false;
                ResetMotionPipeline();
            }

            if (Math.Abs(_inertiaVelY) > 35.0)
            {
                _tpScrollAccY += _inertiaVelY * dt;
                int sy = (int)Math.Truncate(_tpScrollAccY);
                if (sy != 0)
                {
                    _tpScrollAccY -= sy;
                    output.ScrollY += sy;
                }
                _inertiaVelY *= Math.Pow(0.015, dt);
            }
            else if (_inertiaVelY != 0)
            {
                _inertiaVelY = 0;
                _tpScrollAccY = 0;
            }
        }

        FlushPendingTaps(ref output);
        return output;
    }

    void FlushPendingTaps(ref TouchpadOutput output)
    {
        if (_hidPendingTaps.Count == 0) return;
        foreach (var t in _hidPendingTaps)
        {
            if (t.TapLeftClick) output.TapLeftClick = true;
            if (t.TapRightClick) output.TapRightClick = true;
        }
        _hidPendingTaps.Clear();
    }

    void HidEndCursorFinger(double time, bool btnDown)
    {
        _hidFingerSlot = -1;
        int remaining = (_hidSlotActive[0] ? 1 : 0) + (_hidSlotActive[1] ? 1 : 0);
        if (remaining != 0 || !_gestureActive) return;
        double dur = time - _gestureStartTime;
        if (!_gestureHadPhysicalClick && !_gestureHadScrollOrSwipe && !btnDown)
        {
            var t = new TouchpadOutput();
            if (_gestureMaxFingers == 1 && dur < 0.20 && _gestureTravel1Mm < 1.3)
            {
                t.TapLeftClick = true;
                _hidPendingTaps.Add(t);
            }
            else if (_gestureMaxFingers == 2 && dur < 0.24 && _gestureTravel1Mm < 1.6 && _gestureTravel2Mm < 1.6)
            {
                t.TapRightClick = true;
                _hidPendingTaps.Add(t);
            }
        }
        _gestureActive = false;
        _gestureTravel1Mm = _gestureTravel2Mm = 0;
        _gestureHadPhysicalClick = _gestureHadScrollOrSwipe = false;
    }

    List<int> ActiveSlots()
    {
        var slots = new List<int>(2);
        if (_hidSlotActive[0]) slots.Add(0);
        if (_hidSlotActive[1]) slots.Add(1);
        return slots;
    }
}

namespace GamepadMouseBar.Core;

/// <summary>The OS side of a fullscreen toggle. The app implements it with Win32; tests fake it.</summary>
public interface IFullscreenHost
{
    long ForegroundWindow();
    bool IsWindow(long hwnd);
    bool IsFullscreen(long hwnd);
    void TapEscape();
    void TapF11();
    /// <summary>Blocks the calling (key worker) thread. Never called on the cursor thread.</summary>
    void Sleep(int ms);
    double Now();
    void Log(string message);
}

public enum FullscreenToggleResult
{
    NoWindow,
    /// <summary>F11 sent and the window became full screen.</summary>
    Entered,
    /// <summary>F11 sent but the window did not cover the monitor within the settle time.</summary>
    EnterUnconfirmed,
    /// <summary>Esc was enough.</summary>
    ExitedByEsc,
    /// <summary>Esc did nothing within the check delay, so F11 (the toggle that entered) was sent.</summary>
    ExitedByF11,
    /// <summary>Esc changed the foreground (or closed the window): no F11, it would hit another window.</summary>
    ExitForegroundChanged,
    /// <summary>Still full screen after Esc and F11.</summary>
    ExitFailed
}

/// <summary>
/// Options short press: toggle the foreground window's full screen. Runs on the key worker thread
/// (it sleeps), never on the 1000 Hz cursor thread.
///
/// Enter: F11, then wait (bounded) until the window really covers the monitor, so the next queued
/// toggle sees the true state. Exit: Esc first; check again after <see cref="EscCheckMs"/>; only if
/// the SAME window is still foreground and still full screen send F11. v3 fired F11 from the cursor
/// loop off a timer that started before the queued Esc had even been injected, and toggled apps
/// straight back into full screen.
/// </summary>
public sealed class FullscreenToggler
{
    public const int EscCheckMs = 150;
    public const int SettleMs = 450;
    public const int PollMs = 25;

    readonly IFullscreenHost _host;
    readonly SelfFullscreenRegistry _registry;

    public FullscreenToggler(IFullscreenHost host, SelfFullscreenRegistry registry)
    {
        _host = host;
        _registry = registry;
    }

    public FullscreenToggleResult Toggle()
    {
        long hwnd = _host.ForegroundWindow();
        if (hwnd == 0 || !_host.IsWindow(hwnd)) return FullscreenToggleResult.NoWindow;

        if (!_host.IsFullscreen(hwnd))
        {
            // Mark before F11 so PauseMonitor never sees our fullscreen window unmarked.
            _registry.Mark(hwnd, _host.Now());
            _host.TapF11();
            _host.Log("fullscreen enter: F11");
            if (WaitFor(hwnd, wantFullscreen: true, SettleMs)) return FullscreenToggleResult.Entered;
            _host.Log("fullscreen enter: window did not cover the monitor");
            return FullscreenToggleResult.EnterUnconfirmed;
        }

        _host.TapEscape();
        _host.Log("fullscreen exit: Esc");
        if (WaitFor(hwnd, wantFullscreen: false, EscCheckMs))
        {
            _registry.Unmark(hwnd);
            return FullscreenToggleResult.ExitedByEsc;
        }
        if (!_host.IsWindow(hwnd) || _host.ForegroundWindow() != hwnd)
        {
            _registry.Unmark(hwnd);
            _host.Log("fullscreen exit: foreground changed after Esc, no F11");
            return FullscreenToggleResult.ExitForegroundChanged;
        }

        _host.TapF11();
        _host.Log("fullscreen exit fallback: F11 (still fullscreen " + EscCheckMs + " ms after Esc)");
        if (WaitFor(hwnd, wantFullscreen: false, SettleMs))
        {
            _registry.Unmark(hwnd);
            return FullscreenToggleResult.ExitedByF11;
        }
        _host.Log("fullscreen exit: window still fullscreen after Esc + F11");
        return FullscreenToggleResult.ExitFailed;
    }

    /// <summary>Polls until the window reaches the wanted state, or the timeout passes (checked once more at the end).</summary>
    bool WaitFor(long hwnd, bool wantFullscreen, int timeoutMs)
    {
        int waited = 0;
        while (true)
        {
            if (!_host.IsWindow(hwnd)) return !wantFullscreen;
            if (_host.IsFullscreen(hwnd) == wantFullscreen) return true;
            if (waited >= timeoutMs) return false;
            int step = Math.Min(PollMs, timeoutMs - waited);
            _host.Sleep(step);
            waited += step;
        }
    }
}

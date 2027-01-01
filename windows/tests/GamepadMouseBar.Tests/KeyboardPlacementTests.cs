using GamepadMouseBar.Core;
using Xunit;

namespace GamepadMouseBar.Tests;

/// <summary>
/// On-screen keyboard vs. Windows 11 Start / Search (KeyboardPlacement, KeyboardOcclusionAvoider).
/// Geometry of Jack's photos: 4K TV at 200 % = 1920 x 1080 logical, taskbar 48 -> work area 1920 x 1032.
/// The keyboard there is 1171 x 398 (61 % of the width, KeyboardForm.ApplyLayoutForPoint), margin 19,
/// so home (bottom center) is 374,615. Start (~660 wide) and Search (~812 wide) sit centered 12 px
/// above the taskbar and cover the middle of the keyboard rows.
/// </summary>
public class KeyboardPlacementTests
{
    static readonly PixelRect WorkArea = new(0, 0, 1920, 1032);
    const int BaseW = 1171, BaseH = 398, Margin = 19, Gap = 12;
    static readonly PixelRect Home = new(374, 615, BaseW, BaseH);
    static readonly PixelRect HomeTop = new(374, 19, BaseW, BaseH);
    static readonly PixelRect StartMenu = new(630, 300, 660, 720);
    static readonly PixelRect SearchPanel = new(554, 280, 812, 740);
    // Start with the Phone Link side panel: the pair is centered, Start shifted left.
    static readonly PixelRect StartWithPhone = new(440, 300, 660, 720);
    static readonly PixelRect PhoneLink = new(1112, 300, 380, 720);

    static KeyboardPlacementInput Input(PixelRect home, params PixelRect[] obstacles) =>
        new(WorkArea, BaseW, BaseH, home, obstacles, null, Margin, Gap);

    static void AssertFullyClear(PixelRect r, params PixelRect[] obstacles)
    {
        Assert.True(WorkArea.ContainsRect(r), "inside the work area: " + r);
        foreach (var o in obstacles)
        {
            Assert.False(r.Intersects(o), r + " overlaps " + o);
            Assert.True(KeyboardPlacement.IsClear(r, new[] { o }, Gap), r + " keeps the gap to " + o);
        }
    }

    [Fact]
    public void PhotographedCase_HomeIsCoveredByStartAndSearch()
    {
        // The bug as photographed: only both ends of the rows stick out.
        Assert.True(Home.Intersects(StartMenu));
        Assert.True(Home.Intersects(SearchPanel));
        Assert.True(Home.X < StartMenu.X && Home.Right > StartMenu.Right, "both ends stick out beside Start");
        Assert.True(Home.X < SearchPanel.X && Home.Right > SearchPanel.Right, "both ends stick out beside Search");
    }

    [Fact]
    public void StartMenu_KeyboardGoesRightAboveIt_FullyVisible()
    {
        var d = KeyboardPlacement.Decide(Input(Home, StartMenu));
        Assert.Equal(KeyboardPlacementKind.Clear, d.Kind);
        AssertFullyClear(d.Rect, StartMenu);
        Assert.Equal(new PixelRect(573, 25, 773, 263), d.Rect);
        Assert.Equal(0.66, d.Scale, 3);
        Assert.Equal(StartMenu.Y - Gap, d.Rect.Bottom); // hugs the panel: its search box is right below
        Assert.Equal(Home.CenterX, d.Rect.CenterX, 0);  // still centered
    }

    [Fact]
    public void SearchPanel_KeyboardGoesRightAboveIt_SearchBoxStaysVisible()
    {
        var d = KeyboardPlacement.Decide(Input(Home, SearchPanel));
        Assert.Equal(KeyboardPlacementKind.Clear, d.Kind);
        AssertFullyClear(d.Rect, SearchPanel);
        Assert.Equal(new PixelRect(596, 21, 726, 247), d.Rect);
        Assert.Equal(0.62, d.Scale, 3);
        // The search box is the top strip of the panel: not covered.
        var searchBox = new PixelRect(SearchPanel.X + 24, SearchPanel.Y + 20, SearchPanel.Width - 48, 56);
        Assert.False(d.Rect.Intersects(searchBox));
    }

    [Fact]
    public void StartPlusPhoneLinkPanel_ClearOfBoth()
    {
        var d = KeyboardPlacement.Decide(Input(Home, StartWithPhone, PhoneLink));
        Assert.Equal(KeyboardPlacementKind.Clear, d.Kind);
        AssertFullyClear(d.Rect, StartWithPhone, PhoneLink);
        Assert.True(d.Scale >= 0.6, "still a large keyboard: " + d.Scale);
        Assert.True(d.Rect.Bottom <= StartWithPhone.Y - Gap);
    }

    [Fact]
    public void FlyoutClosed_HomeAtFullSize()
    {
        var d = KeyboardPlacement.Decide(Input(Home));
        Assert.Equal(KeyboardPlacementKind.Home, d.Kind);
        Assert.Equal(Home, d.Rect);
        Assert.Equal(1.0, d.Scale);
    }

    [Fact]
    public void KeyboardAlreadyClear_StaysHome()
    {
        // Quick settings bottom-right, beside the keyboard: no overlap, no movement.
        var quick = new PixelRect(1560, 520, 348, 500);
        var d = KeyboardPlacement.Decide(Input(Home, quick));
        Assert.Equal(KeyboardPlacementKind.Home, d.Kind);
        Assert.Equal(Home, d.Rect);
        // Keyboard flipped to the top while Start is open below it... Start reaches y 300 < 417: it overlaps.
        Assert.Equal(KeyboardPlacementKind.Clear, KeyboardPlacement.Decide(Input(HomeTop, StartMenu)).Kind);
        // A short flyout that ends below the top keyboard: the top keyboard stays.
        var low = new PixelRect(630, 500, 660, 520);
        Assert.Equal(KeyboardPlacementKind.Home, KeyboardPlacement.Decide(Input(HomeTop, low)).Kind);
    }

    [Fact]
    public void SliverOverlap_SmallestShiftAtFullSize()
    {
        // Notification center on the right covers the last 17 px of the rows: shift left, keep 100 %.
        var notif = new PixelRect(1528, 12, 380, 1008);
        var d = KeyboardPlacement.Decide(Input(Home, notif));
        Assert.Equal(KeyboardPlacementKind.Clear, d.Kind);
        Assert.Equal(1.0, d.Scale);
        Assert.Equal(Home.Y, d.Rect.Y);
        Assert.Equal(notif.X - Gap - BaseW, d.Rect.X);
        AssertFullyClear(d.Rect, notif);
    }

    [Fact]
    public void FlyoutOnAnotherMonitor_IsIgnored()
    {
        var other = new PixelRect(1920 + 630, 300, 660, 720);
        var d = KeyboardPlacement.Decide(Input(Home, other));
        Assert.Equal(KeyboardPlacementKind.Home, d.Kind);
    }

    [Fact]
    public void SecondMonitor_WorkAreaOffset()
    {
        var wa = new PixelRect(-1920, 0, 1920, 1032);
        var home = new PixelRect(-1920 + 374, 615, BaseW, BaseH);
        var start = new PixelRect(-1920 + 630, 300, 660, 720);
        var d = KeyboardPlacement.Decide(new KeyboardPlacementInput(wa, BaseW, BaseH, home, new[] { start }, null, Margin, Gap));
        Assert.Equal(KeyboardPlacementKind.Clear, d.Kind);
        Assert.Equal(new PixelRect(-1920 + 573, 25, 773, 263), d.Rect);
    }

    [Fact]
    public void PhysicalPixels_SameAnswerScaled()
    {
        // The app is per-monitor DPI aware: the same TV in physical pixels (3840 x 2064 work area).
        var wa = new PixelRect(0, 0, 3840, 2064);
        var home = new PixelRect(749, 1231, 2342, 796);
        var start = new PixelRect(1260, 600, 1320, 1440);
        var d = KeyboardPlacement.Decide(new KeyboardPlacementInput(wa, 2342, 796, home, new[] { start }, null, 37, 24));
        Assert.Equal(KeyboardPlacementKind.Clear, d.Kind);
        Assert.Equal(0.66, d.Scale, 3);
        Assert.Equal(start.Y - 24, d.Rect.Bottom);
    }

    [Fact]
    public void AnchorIsNotCoveredWhenThereIsAChoice()
    {
        // A flyout covers home; the keyboard fits right below it (closest to home) or right above it.
        // The pointer is where the spot below would be: the spot above wins.
        var flyout = new PixelRect(100, 350, 500, 250);
        var home = new PixelRect(50, 400, 600, 200);
        var input = new KeyboardPlacementInput(WorkArea, 600, 200, home, new[] { flyout }, (350, 700), Margin, Gap);
        var d = KeyboardPlacement.Decide(input);
        Assert.Equal(KeyboardPlacementKind.Clear, d.Kind);
        Assert.False(d.Rect.Inflate(KeyboardPlacement.AnchorRadius).Contains(350, 700), "does not cover the pointer: " + d.Rect);
        AssertFullyClear(d.Rect, flyout);
        Assert.Equal(new PixelRect(50, 138, 600, 200), d.Rect);
        // Without the anchor the (closer) spot below wins.
        Assert.Equal(new PixelRect(50, 612, 600, 200), KeyboardPlacement.Decide(input with { Anchor = null }).Rect);
    }

    [Fact]
    public void NoFit_SmallScreen_LeastOverlapAtMinScale()
    {
        var wa = new PixelRect(0, 0, 1280, 680);
        var home = new PixelRect(180, 349, 920, 313);
        var huge = new PixelRect(200, 60, 880, 608);
        var d = KeyboardPlacement.Decide(new KeyboardPlacementInput(wa, 920, 313, home, new[] { huge }, null, 18, 12));
        Assert.Equal(KeyboardPlacementKind.LeastOverlap, d.Kind);
        Assert.Equal(KeyboardPlacement.MinScale, d.Scale);
        Assert.Equal(new PixelRect(18, 18, 460, 156), d.Rect);
        Assert.True(wa.ContainsRect(d.Rect));
        long homeOverlap = home.Intersect(huge).Area;
        Assert.True(d.OverlapArea < homeOverlap / 4, "far less hidden than at home");
        Assert.Equal(d.OverlapArea, d.Rect.Intersect(huge).Area);
    }

    [Fact]
    public void ClampInto_KeepsMargins()
    {
        var r = KeyboardPlacement.ClampInto(new PixelRect(-50, 2000, 400, 100), WorkArea, 19);
        Assert.Equal(new PixelRect(19, 1032 - 19 - 100, 400, 100), r);
    }

    [Fact]
    public void PixelRect_Basics()
    {
        var a = new PixelRect(0, 0, 10, 10);
        Assert.True(a.Intersects(new PixelRect(9, 9, 5, 5)));
        Assert.False(a.Intersects(new PixelRect(10, 0, 5, 5)), "touching edges do not overlap");
        Assert.Equal(new PixelRect(5, 5, 5, 5), a.Intersect(new PixelRect(5, 5, 10, 10)));
        Assert.True(a.Intersect(new PixelRect(20, 20, 1, 1)).IsEmpty);
        Assert.Equal(new PixelRect(-2, -2, 14, 14), a.Inflate(2));
        Assert.Equal(PixelRect.FromLtrb(1, 2, 4, 6), new PixelRect(1, 2, 3, 4));
    }
}

public class KeyboardOcclusionAvoiderTests
{
    static readonly PixelRect WorkArea = new(0, 0, 1920, 1032);
    static readonly PixelRect Home = new(374, 615, 1171, 398);
    static readonly PixelRect StartMenu = new(630, 300, 660, 720);
    static readonly PixelRect SearchPanel = new(554, 280, 812, 740);

    static KeyboardPlacementInput Input(PixelRect home, params PixelRect[] obstacles) =>
        new(WorkArea, 1171, 398, home, obstacles, null, 19, 12);

    [Fact]
    public void OpenStart_MovesAtOnce_CloseStart_RestoresAfterDelay()
    {
        var a = new KeyboardOcclusionAvoider();
        var s0 = a.Update(Input(Home), 0.0);
        Assert.Equal(KeyboardAvoidEvent.None, s0.Event);
        Assert.Equal(Home, s0.Rect);

        var s1 = a.Update(Input(Home, StartMenu), 0.2);
        Assert.Equal(KeyboardAvoidEvent.Moved, s1.Event);
        Assert.False(s1.Rect.Intersects(StartMenu));
        Assert.True(a.Avoiding);

        var s2 = a.Update(Input(Home, StartMenu), 0.4);
        Assert.Equal(KeyboardAvoidEvent.None, s2.Event);
        Assert.Equal(s1.Rect, s2.Rect);

        // Start closes: not home yet (hysteresis) ...
        var s3 = a.Update(Input(Home), 0.6);
        Assert.Equal(KeyboardAvoidEvent.None, s3.Event);
        Assert.Equal(s1.Rect, s3.Rect);
        var s4 = a.Update(Input(Home), 0.8);
        Assert.Equal(s1.Rect, s4.Rect);
        // ... then back home at full size once clear for RestoreDelaySeconds.
        var s5 = a.Update(Input(Home), 0.6 + KeyboardOcclusionAvoider.RestoreDelaySeconds);
        Assert.Equal(KeyboardAvoidEvent.Restored, s5.Event);
        Assert.Equal(Home, s5.Rect);
        Assert.Equal(1.0, s5.Scale);
        Assert.False(a.Avoiding);
    }

    [Fact]
    public void StartToSearchSwitch_NoBounceHome()
    {
        var a = new KeyboardOcclusionAvoider();
        var moved = a.Update(Input(Home, StartMenu), 0);
        // One poll with nothing (Start closed, Search not open yet) ...
        var gap = a.Update(Input(Home), 0.2);
        Assert.Equal(moved.Rect, gap.Rect);
        // ... then Search: the spot above Start also clears Search? Search is taller, it covers it: reflow.
        var s = a.Update(Input(Home, SearchPanel), 0.4);
        Assert.False(s.Rect.Intersects(SearchPanel));
        Assert.NotEqual(Home, s.Rect);
        Assert.Equal(KeyboardAvoidEvent.Reflowed, s.Event);
        // The blink restarted the restore timer: Search closing needs the full delay again.
        Assert.Equal(s.Rect, a.Update(Input(Home), 0.5).Rect);
        Assert.Equal(KeyboardAvoidEvent.Restored, a.Update(Input(Home), 0.5 + KeyboardOcclusionAvoider.RestoreDelaySeconds).Event);
    }

    [Fact]
    public void FlickeringFlyout_NeverOscillates()
    {
        var a = new KeyboardOcclusionAvoider();
        var first = a.Update(Input(Home, StartMenu), 0);
        int moves = 0;
        for (int i = 1; i <= 20; i++)
        {
            // Start "blinks" (cloak / uncloak during its animation) every other 100 ms poll.
            var step = a.Update(i % 2 == 0 ? Input(Home, StartMenu) : Input(Home), i * 0.1);
            if (step.Event != KeyboardAvoidEvent.None) moves++;
            Assert.Equal(first.Rect, step.Rect);
        }
        Assert.Equal(0, moves);
    }

    [Fact]
    public void FlyoutResizesButAvoidingSpotStaysClear_NoMovement()
    {
        var a = new KeyboardOcclusionAvoider();
        var first = a.Update(Input(Home, StartMenu), 0);
        // Start grows sideways / shrinks a bit (All apps list): the spot above is still clear.
        var s = a.Update(Input(Home, new PixelRect(600, 310, 720, 710)), 0.2);
        Assert.Equal(KeyboardAvoidEvent.None, s.Event);
        Assert.Equal(first.Rect, s.Rect);
    }

    [Fact]
    public void UserDragsWhileAvoiding_DropSpotKept_HomeRestoredLater()
    {
        var a = new KeyboardOcclusionAvoider();
        var first = a.Update(Input(Home, StartMenu), 0);
        // Jack drags the (scaled) keyboard to the top-left corner: clear of Start -> it stays there.
        var dropped = new PixelRect(19, 19, first.Rect.Width, first.Rect.Height);
        a.UserPlaced(dropped);
        var newHome = new PixelRect(19, 19, 1171, 398); // the caller makes the drop spot home
        var s = a.Update(Input(newHome, StartMenu), 0.2);
        Assert.Equal(dropped, s.Rect);
        Assert.Equal(KeyboardAvoidEvent.None, s.Event);
        // Start closes: back to the drop spot at full size.
        a.Update(Input(newHome), 0.4);
        var back = a.Update(Input(newHome), 0.4 + KeyboardOcclusionAvoider.RestoreDelaySeconds);
        Assert.Equal(KeyboardAvoidEvent.Restored, back.Event);
        Assert.Equal(newHome, back.Rect);
    }

    [Fact]
    public void UserDropsOntoTheFlyout_MovedOutAgain()
    {
        var a = new KeyboardOcclusionAvoider();
        var first = a.Update(Input(Home, StartMenu), 0);
        var onStart = new PixelRect(700, 500, first.Rect.Width, first.Rect.Height);
        a.UserPlaced(onStart);
        var s = a.Update(Input(new PixelRect(700, 500, 1171, 398), StartMenu), 0.2);
        Assert.Equal(KeyboardAvoidEvent.Reflowed, s.Event);
        Assert.False(s.Rect.Intersects(StartMenu));
    }

    [Fact]
    public void UserPlacedWhileNotAvoiding_IsANoOp()
    {
        var a = new KeyboardOcclusionAvoider();
        a.UserPlaced(new PixelRect(1, 1, 10, 10));
        Assert.False(a.Avoiding);
        Assert.Equal(Home, a.Update(Input(Home), 0).Rect);
    }

    [Fact]
    public void FlipWhileAvoiding_ResetRedecidesForTheNewHome()
    {
        var a = new KeyboardOcclusionAvoider();
        a.Update(Input(Home, StartMenu), 0);
        a.Reset();
        // Flipped to the top: a short flyout at the bottom no longer overlaps -> home (top) at once.
        var top = new PixelRect(374, 19, 1171, 398);
        var low = new PixelRect(630, 500, 660, 520);
        var s = a.Update(Input(top, low), 0.1);
        Assert.Equal(top, s.Rect);
        Assert.Equal(KeyboardAvoidEvent.None, s.Event);
    }

    [Fact]
    public void LeastOverlapFallback_MovesWhenAClearSpotAppears()
    {
        var wa = new PixelRect(0, 0, 1280, 680);
        var home = new PixelRect(180, 349, 920, 313);
        var huge = new PixelRect(200, 60, 880, 608);
        KeyboardPlacementInput In(params PixelRect[] o) => new(wa, 920, 313, home, o, null, 18, 12);
        var a = new KeyboardOcclusionAvoider();
        var s1 = a.Update(In(huge), 0);
        Assert.Equal(KeyboardPlacementKind.LeastOverlap, s1.Kind);
        Assert.Equal(KeyboardAvoidEvent.None, a.Update(In(huge), 0.2).Event);
        // The flyout shrinks to the right half: a clear spot now exists -> reflow to it.
        var s2 = a.Update(In(new PixelRect(700, 60, 560, 608)), 0.4);
        Assert.Equal(KeyboardAvoidEvent.Reflowed, s2.Event);
        Assert.Equal(KeyboardPlacementKind.Clear, s2.Kind);
    }
}

public class ShellFlyoutPolicyTests
{
    static readonly PixelRect Monitor = new(0, 0, 3840, 2160);

    [Theory]
    [InlineData("StartMenuExperienceHost", true)]
    [InlineData("SearchHost.exe", true)]
    [InlineData("searchapp", true)]
    [InlineData("SearchUI", true)]
    [InlineData("ShellExperienceHost", true)]
    [InlineData("ShellHost", true)]
    [InlineData("TextInputHost", false)] // IME candidates / touch keyboard: never dodge them
    [InlineData("explorer", false)]
    [InlineData("LockApp", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void HostProcesses(string? name, bool expected) => Assert.Equal(expected, ShellFlyoutPolicy.IsHostProcess(name));

    [Fact]
    public void ShownFlyout_VisibleUncloakedRealSize()
    {
        var start = new PixelRect(1260, 600, 1320, 1440);
        Assert.True(ShellFlyoutPolicy.IsShownFlyout(true, false, true, 0, start, Monitor, 2.0));
        Assert.False(ShellFlyoutPolicy.IsShownFlyout(true, false, true, 2, start, Monitor, 2.0), "closed Start: cloaked (DWM_CLOAKED_SHELL)");
        Assert.False(ShellFlyoutPolicy.IsShownFlyout(false, false, true, 0, start, Monitor, 2.0), "hidden");
        Assert.False(ShellFlyoutPolicy.IsShownFlyout(true, true, true, 0, start, Monitor, 2.0), "minimized");
        Assert.False(ShellFlyoutPolicy.IsShownFlyout(true, false, false, 0, start, Monitor, 2.0), "cloak state unknown: fail safe");
        Assert.False(ShellFlyoutPolicy.IsShownFlyout(true, false, true, 0, new PixelRect(0, 0, 80, 80), Monitor, 2.0), "sliver at 200 %");
        Assert.False(ShellFlyoutPolicy.IsShownFlyout(true, false, true, 0, Monitor, Monitor, 2.0), "full-monitor transparent host");
        Assert.False(ShellFlyoutPolicy.IsShownFlyout(true, false, true, 0, new PixelRect(-32000, -32000, 1000, 1000), Monitor, 1.0), "parked off-screen");
    }
}

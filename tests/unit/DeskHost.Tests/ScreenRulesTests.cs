using Mat.Remote.Contracts.Desk;
using Matgate.Agent.Overlay;
using Matgate.Agent.Screen;
using Xunit;

namespace Matgate.DeskHost.Tests;

// The rules of the screen as plain arithmetic (docs/thixdesk-plan.md, Desk-API "Bildschirm: Selbstansicht, Auflösung, Monitore"): the guard of "auto", the marker that puts a
// resolution back after a crash, the viewer's own window, the scaling of a move, the primary monitor, the session a service shows, and where the notice on the PC goes.
// Nothing here touches a real monitor.
public sealed class ScreenRulesTests
{
    // ---- the guard of "auto" -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Auto_shrinks_once_and_refuses_the_picture_chasing_itself()
    {
        var guard = new AutoResolutionGuard();
        var hold = (long)AutoResolutionGuard.HoldOff.TotalMilliseconds;

        // The session opens: the viewer's picture area is smaller than the monitor - one change down is fine.
        guard.Asked(false);
        Assert.Equal(AutoResolutionGuard.Verdict.Apply, guard.Decide((1920, 1080), (1600, 900), 1_000));
        guard.Applied((1920, 1080), (1600, 900), 1_000);

        // The viewer sits on that monitor: its window shrank with it and asks for less - within the hold-off it waits ...
        guard.Asked(false);
        Assert.Equal(AutoResolutionGuard.Verdict.Hold, guard.Decide((1600, 900), (1280, 720), 1_500));
        Assert.Equal(1_000 + hold, guard.HoldsUntil);

        // ... and after it, a second shrink nobody asked for is the loop: refused.
        Assert.Equal(AutoResolutionGuard.Verdict.Loop, guard.Decide((1600, 900), (1280, 720), 1_000 + hold + 1));

        // Growing again is no loop.
        Assert.Equal(AutoResolutionGuard.Verdict.Apply, guard.Decide((1600, 900), (1920, 1080), 1_000 + hold + 1));
    }

    [Fact]
    public void Auto_follows_the_person_at_once_and_never_to_the_size_it_set_last()
    {
        var guard = new AutoResolutionGuard();
        guard.Asked(false);
        guard.Applied((1920, 1080), (1600, 900), 1_000);

        // The size it set last, asked for again (the window bounced back): nothing.
        guard.Asked(false);
        Assert.Equal(AutoResolutionGuard.Verdict.Same, guard.Decide((1280, 720), (1600, 900), 60_000));

        // The person resized the window by hand: followed at once, hold-off or not, and one more shrink is allowed.
        guard.Asked(true);
        Assert.Equal(AutoResolutionGuard.Verdict.Apply, guard.Decide((1600, 900), (1280, 720), 1_100));
        guard.Applied((1600, 900), (1280, 720), 1_100);
        guard.Asked(false);
        Assert.Equal(AutoResolutionGuard.Verdict.Apply, guard.Decide((1280, 720), (1024, 768), 100_000));
        guard.Applied((1280, 720), (1024, 768), 100_000);
        Assert.Equal(AutoResolutionGuard.Verdict.Loop, guard.Decide((1024, 768), (800, 600), 200_000));

        // The current size is never applied.
        Assert.Equal(AutoResolutionGuard.Verdict.Same, guard.Decide((1024, 768), (1024, 768), 200_000));
    }

    [Fact]
    public void Changing_one_monitor_of_several_keeps_every_place()
    {
        DisplayState[] displays =
        [
            new(@"\\.\DISPLAY1", 2560, 1440, 32, 60, 0, 0),
            new(@"\\.\DISPLAY2", 1920, 1080, 32, 60, 2560, 0),
            new(@"\\.\DISPLAY3", 1920, 1080, 32, 60, -1920, 200),
        ];
        var plan = DisplayLayout.Plan(displays, @"\\.\display1", 1600, 900);
        Assert.Equal(3, plan.Count);
        Assert.Equal(new DisplayState(@"\\.\DISPLAY1", 1600, 900, 32, 60, 0, 0), plan[0]);
        Assert.Equal(displays[1], plan[1]);
        Assert.Equal(displays[2], plan[2]);
    }

    [Fact]
    public void A_marker_left_by_a_process_that_is_gone_is_found_and_taken_away()
    {
        var folder = Path.Combine(Path.GetTempPath(), "matgate-marker-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var marker = new DisplayChangeMarker(folder);
            var originals = new List<DisplayState> { new(@"\\.\DISPLAY1", 2560, 1440, 32, 144, 0, 0) };
            marker.Write(new DisplayChangeMarker.Entry(4711, 99, false, originals));
            marker.Write(new DisplayChangeMarker.Entry(4712, 77, true, originals));
            File.WriteAllText(Path.Combine(folder, "display-changed-1.json"), "{ not json");

            // 4712 still runs (same id, same start); 4711 is gone; the broken file goes.
            var left = marker.Leftovers((process, started) => process == 4712 && started == 77);
            var entry = Assert.Single(left);
            Assert.Equal(4711, entry.Process);
            Assert.False(entry.Registry);
            Assert.Equal(originals, entry.Originals);
            Assert.False(File.Exists(Path.Combine(folder, "display-changed-1.json")));

            marker.Delete(4711);
            Assert.DoesNotContain(marker.Leftovers((_, _) => false), found => found.Process == 4711);
            Assert.Single(marker.Leftovers((_, _) => false));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_service_that_starts_with_a_marker_left_starts_a_helper_at_once_to_put_it_back()
    {
        var folder = Path.Combine(Path.GetTempPath(), "matgate-marker-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var marker = new DisplayChangeMarker(folder);
            var started = 0;

            // Nothing left (no folder yet, then an empty one): no helper - the screen stays lazy until somebody looks.
            Assert.False(LeftoverRestore.AtServiceStart(marker, (_, _) => false, () => started++));
            Directory.CreateDirectory(folder);
            Assert.False(LeftoverRestore.AtServiceStart(marker, (_, _) => false, () => started++));

            // The helper that changed a monitor still runs (it is the same process): nothing to do either.
            marker.Write(new DisplayChangeMarker.Entry(4711, 99, true, [new(@"\\.\DISPLAY1", 2560, 1440, 32, 144, 0, 0)]));
            Assert.False(LeftoverRestore.AtServiceStart(marker, (process, when) => process == 4711 && when == 99, () => started++));
            Assert.Equal(0, started);

            // It was ended hard (the update): one helper is started, without a viewer; the marker stays for that helper, which puts the monitors back and takes it away.
            Assert.True(LeftoverRestore.AtServiceStart(marker, (_, _) => false, () => started++));
            Assert.Equal(1, started);
            Assert.Single(marker.Leftovers((_, _) => false));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    // ---- the viewer's own window ---------------------------------------------------------------------------------------------------------------

    private static readonly MonitorInfo[] ThreeMonitors =
    [
        new(0, "DISPLAY2", 0, 0, 2560, 1440, true),
        new(1, "DISPLAY1", -1920, 0, 1920, 1080, false),
        new(2, "DISPLAY3", 0, -1080, 1920, 1080, false),
    ];

    private sealed class FakeWindows(params (long Id, string Title, WindowBounds? Bounds)[] windows) : IWindowList
    {
        public IReadOnlyList<WindowInfo> List() => [.. windows.Select(window => new WindowInfo(window.Id, window.Title, "app", false, window.Bounds is null))];

        public WindowBounds? Bounds(long id) => windows.FirstOrDefault(window => window.Id == id).Bounds;

        public bool Activate(long id) => false;
    }

    [Fact]
    public void The_viewer_is_the_window_with_the_mark_and_its_monitor_is_found_left_of_and_above_the_primary()
    {
        var windows = new FakeWindows(
            (1, "notes.txt - Editor", new WindowBounds(10, 10, 600, 400)),
            (2, "Sitzungen · MatDesk · mgk3f9x2a1 - Brave", new WindowBounds(-1800, 100, 1600, 900)),
            (3, "Terminal", new WindowBounds(100, -900, 800, 600)));
        var found = SelfView.Find(windows, "mgk3f9x2a1", ThreeMonitors);
        Assert.NotNull(found);
        Assert.Equal(2, found!.Window);
        Assert.Equal(1, found.Monitor);

        Assert.Null(SelfView.Find(windows, "mgnothere1", ThreeMonitors));
        // A mark that is no mark is never looked for (an empty one would match every title).
        Assert.Null(SelfView.Find(windows, "", ThreeMonitors));
        Assert.Null(SelfView.Find(windows, "Brave", ThreeMonitors));
        Assert.Null(SelfView.Find(windows, "a b c d e", ThreeMonitors));

        // Above the primary, and a window mostly off every centre: the monitor it covers most.
        Assert.Equal(2, SelfView.MonitorOf(new WindowBounds(100, -900, 800, 600), ThreeMonitors));
        Assert.Equal(0, SelfView.MonitorOf(new WindowBounds(-100, 10, 1000, 300), ThreeMonitors));
        Assert.Equal(-1, SelfView.MonitorOf(new WindowBounds(9000, 9000, 10, 10), ThreeMonitors));

        // Minimised: the viewer, on no monitor.
        var minimised = new FakeWindows((7, "x mgk3f9x2a1", null));
        Assert.Equal(-1, SelfView.Find(minimised, "mgk3f9x2a1", ThreeMonitors)!.Monitor);
    }

    [Fact]
    public void Without_a_choice_the_primary_monitor_is_shown_and_another_one_than_the_viewers()
    {
        // The primary one, wherever a graphics card lists it.
        Assert.Equal(0, SelfView.Primary(ThreeMonitors));
        Assert.Equal(5, SelfView.Primary([new(4, "A", -1920, 0, 1920, 1080, false), new(5, "B", 0, 0, 1920, 1080, true)]));
        Assert.Equal(0, SelfView.Primary([]));
        Assert.Equal(new[] { 1, 0, 2 }, MonitorOrder.PrimaryFirst([false, true, false]));
        Assert.Equal(new[] { 0, 1, 2 }, MonitorOrder.PrimaryFirst([true, false, false]));
        Assert.Equal(new[] { 0, 1 }, MonitorOrder.PrimaryFirst([false, false]));

        // The list in the order of the index: the primary first (as on X11 and macOS), whichever output of which graphics card it is.
        Assert.Equal(new[] { 1, 0, 2 }, MonitorOrder.ByIndex(MonitorOrder.PrimaryFirst([false, true, false])));
        Assert.Equal(new[] { 2, 0, 1 }, MonitorOrder.ByIndex(MonitorOrder.PrimaryFirst([false, false, true])));
        Assert.Equal(new[] { 0, 1 }, MonitorOrder.ByIndex(MonitorOrder.PrimaryFirst([true, false])));

        // The viewer is on the primary: the first other one; on another one: the primary.
        Assert.Equal(1, SelfView.Elsewhere(ThreeMonitors, 0));
        Assert.Equal(0, SelfView.Elsewhere(ThreeMonitors, 2));
        Assert.Null(SelfView.Elsewhere([ThreeMonitors[0]], 0));
    }

    [Fact]
    public void A_move_is_scaled_from_the_picture_it_was_computed_for()
    {
        // Computed on a 2560 x 1440 picture, the monitor is 1280 x 720 now.
        Assert.Equal((640, 360), SelfView.Scale(1280, 720, 2560, 1440, 1280, 720));
        // The same size, or an older viewer without w/h: as it is.
        Assert.Equal((100, 200), SelfView.Scale(100, 200, 1280, 720, 1280, 720));
        Assert.Equal((100, 200), SelfView.Scale(100, 200, 0, 0, 1280, 720));
        // Never outside.
        Assert.Equal((1279, 719), SelfView.Scale(5000, 5000, 0, 0, 1280, 720));
        Assert.Equal((0, 0), SelfView.Scale(-5, -5, 1920, 1080, 1280, 720));
    }

    [Fact]
    public void The_pointer_points_with_its_hot_spot_and_the_monitor_list_notices_every_change()
    {
        // DXGI: the top left corner of the shape; an I-beam's hot spot is in its middle.
        Assert.Equal((104, 208), PointerSpot.HotSpot(100, 200, 4, 8));

        var before = SelfView.Fingerprint(ThreeMonitors);
        Assert.Equal(before, SelfView.Fingerprint([.. ThreeMonitors]));
        Assert.NotEqual(before, SelfView.Fingerprint([ThreeMonitors[0] with { Width = 1920, Height = 1080 }, ThreeMonitors[1], ThreeMonitors[2]]));
        Assert.NotEqual(before, SelfView.Fingerprint([ThreeMonitors[0], ThreeMonitors[1] with { Left = -1600 }, ThreeMonitors[2]]));
        Assert.NotEqual(before, SelfView.Fingerprint([ThreeMonitors[0], ThreeMonitors[1]]));
    }

    [Fact]
    public void Marks_are_short_plain_and_random_looking()
    {
        Assert.True(ScreenFrames.IsMark("mgk3f9x2a1"));
        Assert.True(ScreenFrames.IsMark("abc-12"));
        Assert.False(ScreenFrames.IsMark(null));
        Assert.False(ScreenFrames.IsMark("short"));
        Assert.False(ScreenFrames.IsMark("with space"));
        Assert.False(ScreenFrames.IsMark(new string('a', 41)));
    }

    // ---- which session a service shows --------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_service_shows_the_console_unless_nobody_is_there_and_one_remote_desktop_session_is_in_use()
    {
        SessionCandidate[] oneRdp = [new(1, false, false, false), new(3, true, true, true)];

        // Somebody at the console: the console, whatever else runs.
        Assert.Equal(new SessionChoice.Choice(1, false), SessionChoice.Pick(1, true, oneRdp));

        // Nobody at the console, one remote desktop session with somebody in it: that one.
        Assert.Equal(new SessionChoice.Choice(3, true), SessionChoice.Pick(1, false, oneRdp));

        // Two of them: no guessing - the console (its sign-in screen).
        Assert.Equal(new SessionChoice.Choice(1, false), SessionChoice.Pick(1, false, [.. oneRdp, new(4, true, true, true)]));

        // A disconnected one, or one at its sign-in screen, does not count.
        Assert.Equal(new SessionChoice.Choice(1, false), SessionChoice.Pick(1, false, [new(3, false, true, true)]));
        Assert.Equal(new SessionChoice.Choice(1, false), SessionChoice.Pick(1, false, [new(3, true, true, false)]));

        // The console switching (no session for a moment): the remote one, or nothing.
        Assert.Equal(new SessionChoice.Choice(3, true), SessionChoice.Pick(-1, false, oneRdp));
        Assert.Null(SessionChoice.Pick(-1, false, []));
    }

    [Fact]
    public void A_helper_at_the_console_is_not_misplaced_while_the_console_switches()
    {
        SessionCandidate[] oneRdp = [new(1, true, false, true), new(3, true, true, true)];

        // Somebody at the console, the helper there: where it belongs.
        Assert.False(SessionChoice.Misplaced(1, SessionChoice.Pick(1, true, oneRdp), 1));

        // For a moment no console session (a switch): Pick would name the remote one - the helper at the console stays all the same.
        Assert.False(SessionChoice.Misplaced(-1, SessionChoice.Pick(-1, false, oneRdp), 1));

        // Nobody at the console any more (signed out), the one remote session in use: the helper moves there.
        Assert.True(SessionChoice.Misplaced(1, SessionChoice.Pick(1, false, oneRdp), 1));

        // Nothing to pick: stays.
        Assert.False(SessionChoice.Misplaced(1, null, 1));
    }

    // ---- the tray the notice lives in -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_helper_knocks_at_the_tray_of_the_person_signed_in_not_at_one_of_its_own_account()
    {
        // MatSingleInstance's names: "<product>.ShowWindow.<Environment.UserName>" - the account without its domain, odd characters as '_'.
        Assert.Equal("MatgateAgentTray.ShowWindow.Anna", Matgate.Agent.Desk.DeskNoticeKeeper.TrayPipe(@"PC-ANNA\Anna"));
        Assert.Equal("MatgateAgentTray.ShowWindow.Anna_B_", Matgate.Agent.Desk.DeskNoticeKeeper.TrayPipe(@"FIRMA\Anna B."));
        Assert.Equal("MatgateAgentTray.ShowWindow.max-m_1", Matgate.Agent.Desk.DeskNoticeKeeper.TrayPipe("max-m_1"));
        // SYSTEM's own would be this - never the person's.
        Assert.NotEqual(Matgate.Agent.Desk.DeskNoticeKeeper.TrayPipe(@"NT AUTHORITY\SYSTEM"), Matgate.Agent.Desk.DeskNoticeKeeper.TrayPipe(@"PC-ANNA\Anna"));
    }

    // ---- the notice on the PC ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_frame_and_the_bar_go_on_the_monitor_shown_and_the_others_get_a_hint()
    {
        OverlayScreen[] screens =
        [
            new(new OverlayRect(0, 0, 2560, 1440), 1.5, true),
            new(new OverlayRect(-1920, 0, 1920, 1080), 1.0, false),
        ];

        // The snapshot says the left monitor is shown.
        var plan = OverlayLayout.Plan(screens, new OverlayRect(-1920, 0, 1920, 1080));
        Assert.Equal(6, plan.Count);
        var bar = plan.Single(piece => piece.Part == OverlayPart.Bar);
        Assert.Equal(new OverlayRect(-1920 + ((1920 - 640) / 2), 6, 640, 56), bar.Area);
        Assert.Equal(new OverlayRect(-1920, 0, 1920, 6), plan.Single(piece => piece.Part == OverlayPart.Top).Area);
        Assert.Equal(new OverlayRect(-1920, 1080 - 6, 1920, 6), plan.Single(piece => piece.Part == OverlayPart.Bottom).Area);
        Assert.Equal(new OverlayRect(-6, 6, 6, 1080 - 12), plan.Single(piece => piece.Part == OverlayPart.Right).Area);
        var hint = plan.Single(piece => piece.Part == OverlayPart.Hint);
        Assert.Equal(1.5, hint.Scaling);
        Assert.True(hint.Area.X >= 0 && hint.Area.Right <= 2560 && hint.Area.Y == 0);

        // Nothing said: the primary one, at its own scale (9 px frame at 150 %).
        var primary = OverlayLayout.Plan(screens, null);
        Assert.Equal(new OverlayRect(0, 0, 2560, 9), primary.Single(piece => piece.Part == OverlayPart.Top).Area);
        Assert.Equal(new OverlayRect(0 + ((2560 - 960) / 2), 9, 960, 84), primary.Single(piece => piece.Part == OverlayPart.Bar).Area);

        // No hints when asked for none.
        Assert.Equal(5, OverlayLayout.Plan(screens, null, hints: false).Count);

        // A program with a larger bar (ThixDesk's 900 x 58) gets it from Plan, within the same caps.
        Assert.Equal(new OverlayRect(-1920 + ((1920 - 768) / 2), 6, 768, 58), OverlayLayout.Plan(screens, new OverlayRect(-1920, 0, 1920, 1080), barWidth: 900, barHeight: 58).Single(piece => piece.Part == OverlayPart.Bar).Area);
    }

    [Fact]
    public void The_frame_stays_thin_and_the_bar_small_on_a_small_or_turned_down_monitor()
    {
        Assert.Equal(2, OverlayLayout.Frame(0.25));
        Assert.Equal(6, OverlayLayout.Frame(1.0));
        Assert.Equal(12, OverlayLayout.Frame(3.0));

        // 800 x 600 at 175 %: at most 40 % of the width and 8 % of the height.
        var bar = OverlayLayout.Bar(new OverlayRect(0, 0, 800, 600), 1.75);
        Assert.Equal(320, bar.Width);
        Assert.Equal(48, bar.Height);
        Assert.Equal(240, bar.X);
    }

    [Fact]
    public void The_notice_is_laid_out_again_when_a_monitor_changes_or_another_one_is_shown()
    {
        OverlayScreen[] screens = [new(new OverlayRect(0, 0, 3840, 2160), 1.5, true), new(new OverlayRect(3840, 0, 1920, 1080), 1.0, false)];
        var before = OverlayLayout.Fingerprint(screens, null);
        Assert.Equal(before, OverlayLayout.Fingerprint([.. screens], null));
        Assert.NotEqual(before, OverlayLayout.Fingerprint([screens[0] with { Bounds = new OverlayRect(0, 0, 1280, 720) }, screens[1] with { Bounds = new OverlayRect(1280, 0, 1920, 1080) }], null));
        Assert.NotEqual(before, OverlayLayout.Fingerprint([screens[0] with { Scaling = 1.0 }, screens[1]], null));
        Assert.NotEqual(before, OverlayLayout.Fingerprint(screens, new OverlayRect(3840, 0, 1920, 1080)));

        // The monitor shown turned down from 3840 to 1280: the frame follows, nothing reaches onto the neighbour.
        OverlayScreen[] after = [screens[0] with { Bounds = new OverlayRect(0, 0, 1280, 720) }, screens[1] with { Bounds = new OverlayRect(1280, 0, 1920, 1080) }];
        foreach (var piece in OverlayLayout.Plan(after, new OverlayRect(0, 0, 1280, 720)).Where(piece => piece.Part != OverlayPart.Hint))
        {
            Assert.True(piece.Area.X >= 0 && piece.Area.Right <= 1280 && piece.Area.Bottom <= 720, piece.Part + " " + piece.Area);
        }
    }
}

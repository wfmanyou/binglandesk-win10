using System.Text.Json;

namespace BingLan.TaskbarHideSpike;

internal static class SelfTest
{
    internal static int Run()
    {
        var assertions = 0;
        foreach (var (name, process, expected) in new[]
        {
            ("Shell_TrayWnd", "Explorer", ForegroundKind.Taskbar),
            ("Shell_SecondaryTrayWnd", "explorer", ForegroundKind.Taskbar),
            ("Shell_TrayWnd", "other", ForegroundKind.Ordinary),
            ("Xaml_WindowedPopupClass", "explorer", ForegroundKind.TrayPopup),
            ("TopLevelWindowForOverflowXamlIsland", "explorer", ForegroundKind.TrayPopup),
            ("NotifyIconOverflowWindow", "explorer", ForegroundKind.TrayPopup),
            ("Windows.UI.Core.CoreWindow", "StartMenuExperienceHost", ForegroundKind.SystemPanel),
            ("Windows.UI.Core.CoreWindow", "SearchHost", ForegroundKind.SystemPanel),
            ("Windows.UI.Core.CoreWindow", "SearchApp", ForegroundKind.SystemPanel),
            ("Windows.UI.Core.CoreWindow", "ShellExperienceHost", ForegroundKind.SystemPanel),
            ("Windows.UI.Core.CoreWindow", "ShellHost", ForegroundKind.SystemPanel),
            ("Windows.UI.Core.CoreWindow", "other", ForegroundKind.Ordinary),
            ("ControlCenterWindow", "ShellHost", ForegroundKind.SystemPanel),
            ("ControlCenterWindow", "ShellExperienceHost", ForegroundKind.SystemPanel),
            ("ControlCenterWindow", "other", ForegroundKind.Ordinary),
            ("NotificationCenterWindow", "ShellHost", ForegroundKind.SystemPanel),
            ("NotificationCenterWindow", "other", ForegroundKind.Ordinary),
            ("DV2ControlHost", "explorer", ForegroundKind.SystemPanel),
            ("Progman", "explorer", ForegroundKind.Ordinary),
            ("CabinetWClass", "explorer", ForegroundKind.Ordinary),
            ("CabinetWClass", "", ForegroundKind.Unknown),
            ("", "", ForegroundKind.Unknown),
        })
            Equal(expected, HideRules.Classify(name, process), $"classify {name}/{process}");

        foreach (var (foreground, hidden, shown) in new[]
        {
            (ForegroundKind.Unknown, BarMode.Keep, BarMode.Keep),
            (ForegroundKind.Ordinary, BarMode.Hide, BarMode.Hide),
            (ForegroundKind.SystemPanel, BarMode.Show, BarMode.Show),
            (ForegroundKind.Taskbar, BarMode.Hide, BarMode.Show),
            (ForegroundKind.TrayPopup, BarMode.Hide, BarMode.Show),
        })
        {
            Equal(hidden, HideRules.Decide(foreground, false), $"hidden/{foreground}");
            Equal(shown, HideRules.Decide(foreground, true), $"shown/{foreground}");
        }

        Equal(true, HideRules.PanelSessionEnded(ForegroundKind.Taskbar, 600, false), "panel left focus on taskbar");
        Equal(false, HideRules.PanelSessionEnded(ForegroundKind.Taskbar, 599, false), "panel closing");
        Equal(false, HideRules.PanelSessionEnded(ForegroundKind.Taskbar, 600, true), "pointer on taskbar");
        Equal(false, HideRules.PanelSessionEnded(ForegroundKind.SystemPanel, 600, false), "panel open");

        Equal(true, HideRules.ShouldReleaseFocus(true, false, null, true), "initial handoff");
        Equal(false, HideRules.ShouldReleaseFocus(false, false, null, false), "taskbar focus alone");
        Equal(true, HideRules.ShouldReleaseFocus(false, true, null, false), "panel session over");
        Equal(false, HideRules.ShouldReleaseFocus(false, true, null, true), "modifier");
        Equal(true, HideRules.ShouldReleaseFocus(false, false, 0, true), "minimize start");
        Equal(true, HideRules.ShouldReleaseFocus(false, false, 450, true), "minimize boundary");
        Equal(false, HideRules.ShouldReleaseFocus(false, false, 451, true), "after minimize");
        Equal(false, HideRules.ShouldReleaseFocus(false, false, -1, true), "future minimize");

        Rect upper = new(-3840, -2160, 0, 0), lower = new(-3840, 0, 0, 1440);
        Rect side = new(0, -2160, 2560, 0);
        Rect collapsed = new(-3840, -2, 0, 82);
        Equal(upper, HideRules.BarMonitor(collapsed, lower, [side, lower, upper]), "upper collapsed monitor");
        Equal(side, HideRules.BarMonitor(new(0, -2, 2560, 82), lower, [upper, side, lower]), "side collapsed monitor");
        Equal(2, HideRules.VisibleHeight(collapsed, upper, true), "collapsed height");
        Equal(0, HideRules.VisibleHeight(collapsed, upper, false), "hidden height");
        Equal(0, HideRules.VisibleHeight(collapsed, side, true), "no horizontal overlap");
        Equal(84, HideRules.VisibleHeight(new(-3840, -84, 0, 0), upper, true), "expanded height");
        Equal(0, HideRules.VisibleHeight(new(-3840, 10, 0, 84), upper, true), "offscreen height");

        foreach (var (args, valid) in new (string[], bool)[]
        {
            ([], false), (["--no-guard"], false), (["--seconds", "9"], false),
            (["--seconds", "10"], true), (["--seconds", "900"], true), (["--seconds", "901"], false),
            (["--seconds", "-10"], false), (["--seconds", "10", "--seconds", "15"], false),
            (["--log", "--seconds", "10"], false), (["--seconds", "10", "--no-guard", "--no-guard"], false),
            (["--no-guard", "--log", "log path.txt", "--seconds", "120"], true),
        })
            Equal(valid, Program.TryRunOptions(args, out _, out _, out _), string.Join(" ", args));

        var explorer = new ExplorerIdentity(123, 456);
        Bar primary = new(10, "Shell_TrayWnd", 123, "explorer", false, false, null, null, null);
        Bar secondary = new(20, "Shell_SecondaryTrayWnd", 123, "explorer", true, false, null, null, null);
        var saved = SavedState.Capture(Guid.NewGuid(), 456, 789, 12345, new(explorer, [primary, secondary]), 2);
        var json = JsonSerializer.Serialize(saved);
        var restored = SavedState.Parse(json);
        Equal(json, JsonSerializer.Serialize(restored), "state round trip");
        Equal((false, false), restored.Target(explorer, primary), "original primary");
        Equal((true, false), restored.Target(explorer, secondary), "original secondary");
        Equal((true, true), restored.Target(explorer with { Pid = 124 }, primary), "Explorer restarted");
        Equal((true, true), restored.Target(explorer with { StartedUtcTicks = 457 }, primary), "Explorer PID reused");
        Equal((true, true), restored.Target(explorer, secondary with { Handle = 30 }), "new secondary");
        Reject("{broken");
        Reject("{}");
        Reject(json.Replace("\"Enabled\":false", "\"Unknown\":false", StringComparison.Ordinal));
        Reject(JsonSerializer.Serialize(saved with { Bars = [saved.Bars[0], saved.Bars[0]] }));

        Console.WriteLine($"selftest: {assertions} assertions passed");
        return 0;

        void Equal<T>(T expected, T actual, string name)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new InvalidOperationException($"{name}: expected {expected}, got {actual}");
            assertions++;
        }

        void Reject(string invalid)
        {
            try { SavedState.Parse(invalid); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                assertions++;
                return;
            }
            throw new InvalidOperationException("Malformed recovery state was accepted.");
        }
    }
}

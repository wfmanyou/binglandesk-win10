namespace BingLan.TaskbarHideSpike;

internal enum ForegroundKind { Unknown, Ordinary, SystemPanel, Taskbar, TrayPopup }
internal enum BarMode { Keep, Hide, Show }

internal static class HideRules
{
    internal static bool IsTaskbar(string name) => name is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    internal static ForegroundKind Classify(string name, string process)
    {
        if (name.Length == 0 || process.Length == 0)
            return ForegroundKind.Unknown;

        if (process.Equals("explorer", StringComparison.OrdinalIgnoreCase))
        {
            if (IsTaskbar(name))
                return ForegroundKind.Taskbar;
            if (name is "Xaml_WindowedPopupClass" or "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow")
                return ForegroundKind.TrayPopup;
            if (name == "DV2ControlHost")
                return ForegroundKind.SystemPanel;
        }

        var host = process.ToLowerInvariant();
        if (name == "Windows.UI.Core.CoreWindow"
            && host is "startmenuexperiencehost" or "searchhost" or "searchapp" or "shellexperiencehost")
            return ForegroundKind.SystemPanel;

        // Notification Center class names are candidates until confirmed on the test build.
        if (host is "shellhost" or "shellexperiencehost"
            && name is "ControlCenterWindow" or "NotificationCenterWindow" or "Windows.UI.Core.CoreWindow")
            return ForegroundKind.SystemPanel;

        return ForegroundKind.Ordinary;
    }

    internal static BarMode Decide(ForegroundKind foreground, bool showingForPanel) => foreground switch
    {
        ForegroundKind.SystemPanel => BarMode.Show,
        ForegroundKind.Taskbar or ForegroundKind.TrayPopup when showingForPanel => BarMode.Show,
        ForegroundKind.Unknown => BarMode.Keep,
        _ => BarMode.Hide,
    };

    // Closing a panel can leave focus on the taskbar; the bar must not stay up for that.
    internal static bool PanelSessionEnded(ForegroundKind foreground, long foregroundMs, bool pointerOverBar) =>
        foreground == ForegroundKind.Taskbar && foregroundMs >= 600 && !pointerOverBar;

    // The Win key focuses the taskbar before Start appears, so focus is only taken away
    // at startup, right after a minimize, or once a panel session is over.
    internal static bool ShouldReleaseFocus(bool initial, bool sessionEnded, long? sinceMinimizeMs, bool modifierHeld) =>
        initial || (sinceMinimizeMs is >= 0 and <= 450) || (sessionEnded && !modifierHeld);

    internal static int VisibleHeight(Rect bar, Rect monitor, bool visible) =>
        visible && bar.Left < monitor.Right && bar.Right > monitor.Left
            ? Math.Max(0, Math.Min(bar.Bottom, monitor.Bottom) - Math.Max(bar.Top, monitor.Top))
            : 0;

    internal static Rect BarMonitor(Rect bar, Rect nearest, IReadOnlyList<Rect> monitors)
    {
        // A collapsed bottom bar can mostly overlap the monitor below its own.
        var bestOverlap = 0;
        var best = nearest;
        foreach (var monitor in monitors)
        {
            if (bar.Top < monitor.Top || bar.Top >= monitor.Bottom || bar.Bottom < monitor.Bottom)
                continue;
            var overlap = Math.Min(bar.Right, monitor.Right) - Math.Max(bar.Left, monitor.Left);
            if (overlap > bestOverlap || (overlap > 0 && overlap == bestOverlap && monitor == nearest))
            {
                bestOverlap = overlap;
                best = monitor;
            }
        }
        return best;
    }
}

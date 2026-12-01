using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BingLan.App.Dock;
using BingLan.App.Interop;
using BingLan.App.Services;
using BingLan.Core.Dock;
using BingLan.Core.TopBar;
using BingLan.App.Windows;

namespace BingLan.App.Tray;

internal sealed class TrayPanelPresenter
{
    private const double TrayPanelGap = 4;
    private const double TrayPanelScreenMargin = 8;
    private const double MinimumTrayPanelHeight = 110;

    private static void Log(string msg)
    {
        try { System.IO.File.AppendAllText(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log"),
            $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}"); } catch { }
    }

    private readonly Func<TopBarSearchPalette> _palette;
    private readonly Action<bool> _backdrop;
    private readonly Action _closeOtherFlyouts;
    private readonly Action _closed;
    private readonly Func<nint, TraySnapshot, bool, CancellationToken,
        Task<(TrayPanelEntry[]? Entries, bool NeedsRetry)>>? _loadHiddenIcons;
    private readonly Action _openNativeTray;
    private readonly Window _owner;
    private readonly Rect _workArea;
    private readonly bool _preferAbove;
    private readonly bool _alignRight;
    private TrayPanelWindow? _panel;
    private nint _previousForeground;

    internal TrayPanelPresenter(
        Window owner,
        FrameworkElement anchor,
        Rect workArea,
        bool preferAbove,
        bool alignRight,
        Func<TopBarSearchPalette> palette,
        Action<bool> backdrop,
        Action closeOtherFlyouts,
        Func<nint, TraySnapshot, bool, CancellationToken,
            Task<(TrayPanelEntry[]? Entries, bool NeedsRetry)>>? loadHiddenIcons,
        Action openNativeTray,
        Action closed)
    {
        _owner = owner;
        _workArea = workArea;
        _preferAbove = preferAbove;
        _alignRight = alignRight;
        _palette = palette;
        _backdrop = backdrop;
        _closeOtherFlyouts = closeOtherFlyouts;
        _loadHiddenIcons = loadHiddenIcons;
        _openNativeTray = openNativeTray;
        _closed = closed;
        Anchor = anchor;
    }

    internal static bool IsSupported =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0)
        && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    internal FrameworkElement Anchor { get; }
    internal TrayPanelWindow? Panel => _panel;
    internal bool IsOpen => _panel is { IsVisible: true };
    internal bool IsPanel(TrayPanelWindow panel) => ReferenceEquals(_panel, panel);

    internal nint ResolveForeground(nint current) =>
        _panel is { } panel && current != 0 && current == new WindowInteropHelper(panel).Handle
            ? DockForegroundRules.EffectiveForeground(current, current,
                DockNativeMethods.IsWindow(_previousForeground) ? _previousForeground : 0)
            : current;

    internal void Open()
    {
        Log($"★ Open() IsOpen={IsOpen} _panel={_panel is not null} _owner.IsLoaded={_owner.IsLoaded} Anchor.IsLoaded={Anchor.IsLoaded}");
        if (IsOpen || !_owner.IsLoaded || !_owner.IsVisible || !Anchor.IsLoaded)
        {
            Log($"  Open() 被入口保护拦截");
            return;
        }
        _closeOtherFlyouts();
        OpenCore();
    }

    internal void Toggle()
    {
        Log($"★ Toggle() IsOpen={IsOpen}");
        if (IsOpen) Close();
        else Open();
    }

    internal void Close()
    {
        Log($"★ Close() _panel={_panel is not null}");
        var panel = _panel;
        _panel = null;
        panel?.Close();
        Log($"  Close() 完成");
    }

    internal void CheckDismissal()
    {
        if (_panel is not { IsVisible: true, IsLoadingHiddenIcons: false } panel) return;
        var pressed = TopBarNativeMethods.IsMouseButtonDown(TopBarNativeMethods.LeftMouseButton)
            || TopBarNativeMethods.IsMouseButtonDown(TopBarNativeMethods.RightMouseButton);
        if (!pressed || !DockNativeMethods.GetCursorPos(out var cursor)) return;
        if (TrayPanelElementContains(panel.SurfaceCard, cursor) || TrayPanelElementContains(Anchor, cursor)) return;
        Close();
    }

    private void OpenCore()
    {
        _previousForeground = DockNativeMethods.GetForegroundWindow();
        if (_previousForeground != 0 && HwndSource.FromHwnd(_previousForeground)?.RootVisual is TrayPanelWindow otherPanel)
        {
            foreach (var presenter in FindPresenters(otherPanel))
            {
                _previousForeground = presenter.ResolveForeground(_previousForeground);
                break;
            }
        }

        var highContrast = AccessibilityThemeManager.IsHighContrastEnabled || SystemParameters.HighContrast;
        var panel = new TrayPanelWindow(anchored: true, activateApp: TrayPanelWindow.ActivateTrayAppAsync)
        {
            Owner = _owner,
            LoadHiddenIconsAsync = _loadHiddenIcons,
            OpenWindowsTray = () =>
            {
                Close();
                _openNativeTray();
            },
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        _panel = panel;
        var palette = _palette();
        ApplyResources(panel, palette, highContrast);
        var placement = ResolvePlacement(panel);
        panel.PreferMenuAbove = placement.Above;
        panel.MaxWidth = placement.MaxWidth;
        panel.MaxHeight = placement.MaxHeight;
        panel.Measure(new Size(panel.MaxWidth, panel.MaxHeight));

        void Place()
        {
            if (!IsPanel(panel) || new WindowInteropHelper(panel).Handle == 0) return;
            var width = (panel.ActualWidth > 0 ? panel.ActualWidth : Math.Min(panel.Width, panel.MaxWidth))
                * placement.ScaleX;
            var minLeft = _workArea.Left + placement.MarginX;
            var maxLeft = Math.Max(minLeft, _workArea.Right - placement.MarginX - width);
            var desiredLeft = _alignRight
                ? placement.AnchorEndX + placement.ShadowRight * placement.ScaleX - width
                : placement.AnchorX - placement.ShadowLeft * placement.ScaleX;
            var left = (int)Math.Round(Math.Clamp(desiredLeft, minLeft, maxLeft));
            var height = panel.ActualHeight > 0 ? panel.ActualHeight : panel.DesiredSize.Height;
            var top = (int)Math.Round(placement.Above
                ? Math.Max(placement.TopLimit, placement.NearEdge - height * placement.ScaleY)
                : placement.NearEdge);
            var handle = new WindowInteropHelper(panel).Handle;
            if (!DockNativeMethods.GetWindowRect(handle, out var bounds) || bounds.Left != left || bounds.Top != top)
            {
                NativeMethods.SetWindowPos(handle, 0, left, top, 0, 0,
                    NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
            }
        }

        panel.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(panel).Handle;
            var style = NativeMethods.GetExStyleOf(handle) | NativeMethods.WsExToolWindow;
            NativeMethods.SetWindowLongPtr(handle, NativeMethods.GwlExStyle, (nint)style);
            Place();
        };
        panel.Loaded += (_, _) => Place();
        panel.SizeChanged += (_, _) => Place();
        if (!highContrast && palette.UseTextShadow)
        {
            panel.ApplyCaptionShadow(palette.UseDarkInk ? Colors.White : Colors.Black);
        }
        _backdrop(!highContrast && palette.AllowBackdropBlur);
        panel.Deactivated += (_, _) =>
        {
            Log($"  panel.Deactivated event");
            var pressingAnchor = TrayPanelElementContains(Anchor, GetCursorPoint())
                && (Anchor is Button { IsPressed: true }
                    || TopBarNativeMethods.IsMouseButtonDown(TopBarNativeMethods.LeftMouseButton));
            _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                Log($"    Deactivated 回调: IsPanel={IsPanel(panel)} panel.IsActive={panel.IsActive} IsRequestingCtx={panel.IsRequestingContextMenu} LoadingHidden={panel.IsLoadingHiddenIcons} pressingAnchor={pressingAnchor}");
                if (IsPanel(panel) && !panel.IsActive && !pressingAnchor
                    && !(Anchor is Button { IsPressed: true } && TrayPanelElementContains(Anchor, GetCursorPoint()))
                    && !panel.IsRequestingContextMenu && !panel.IsLoadingHiddenIcons)
                {
                    Log($"    → Deactivated 触发 Close()");
                    Close();
                }
            });
        };
        panel.HiddenIconsLoadFinished += () =>
        {
            if (!IsPanel(panel) || panel.IsActive || panel.IsRequestingContextMenu) return;
            var foreground = DockNativeMethods.GetForegroundWindow();
            if (foreground != 0 && ShellSurfaceNativeMethods.ClassNameOf(foreground)
                    is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                        or "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow"))
            {
                Close();
            }
        };
        panel.Closing += (_, _) =>
        {
            Log($"  panel.Closing event IsActive={panel.IsActive}");
            if (panel.IsActive) HandBackFocus(_previousForeground);
        };
        panel.Closed += (_, _) =>
        {
            Log($"  panel.Closed event IsPanel={IsPanel(panel)} _panel={_panel is not null}");
            if (IsPanel(panel)) _panel = null;
            _closed();
        };
        TopBarNativeMethods.ConsumeMouseButtonDown(TopBarNativeMethods.LeftMouseButton);
        TopBarNativeMethods.ConsumeMouseButtonDown(TopBarNativeMethods.RightMouseButton);
        Log($"  OpenCore() panel.Show() 前");
        panel.Show();
        Log($"  OpenCore() panel.Show() 后 IsVisible={panel.IsVisible}");
        if (DockNativeMethods.GetForegroundWindow() != new WindowInteropHelper(panel).Handle && panel.Activate())
        {
            panel.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
        Log($"★ OpenCore() 完成");
    }

    private (double ScaleX, double ScaleY, double MarginX, double MarginY,
        double AnchorX, double AnchorEndX, double AnchorY, double AnchorEndY,
        double ShadowLeft, double ShadowRight, double TopLimit, double BottomLimit,
        double NearEdge, bool Above, double MaxWidth, double MaxHeight) ResolvePlacement(TrayPanelWindow panel)
    {
        var scale = VisualTreeHelper.GetDpi(Anchor);
        var marginX = TrayPanelScreenMargin * scale.DpiScaleX;
        var marginY = TrayPanelScreenMargin * scale.DpiScaleY;
        var anchorOrigin = Anchor.PointToScreen(new Point());
        var anchorEnd = Anchor.PointToScreen(new Point(Anchor.ActualWidth, Anchor.ActualHeight));
        var shadow = panel.SurfaceCard.Margin;
        var opensUpward = _preferAbove;
        var topLimit = _workArea.Top + marginY;
        var bottomLimit = Math.Max(topLimit, _workArea.Bottom - marginY);
        double NearEdge(bool upward) => Math.Clamp(upward
            ? anchorOrigin.Y + (shadow.Bottom - TrayPanelGap) * scale.DpiScaleY
            : anchorEnd.Y + (TrayPanelGap - shadow.Top) * scale.DpiScaleY, topLimit, bottomLimit);
        var nearEdge = NearEdge(opensUpward);
        var availableHeight = opensUpward ? nearEdge - topLimit : bottomLimit - nearEdge;
        if (availableHeight < MinimumTrayPanelHeight * scale.DpiScaleY)
        {
            var otherEdge = NearEdge(!opensUpward);
            var otherHeight = opensUpward ? bottomLimit - otherEdge : otherEdge - topLimit;
            if (otherHeight > availableHeight)
            {
                opensUpward = !opensUpward;
                nearEdge = otherEdge;
                availableHeight = otherHeight;
            }
            if (availableHeight < MinimumTrayPanelHeight * scale.DpiScaleY)
            {
                nearEdge = opensUpward ? bottomLimit : topLimit;
                availableHeight = bottomLimit - topLimit;
            }
        }
        return (scale.DpiScaleX, scale.DpiScaleY, marginX, marginY,
            anchorOrigin.X, anchorEnd.X, anchorOrigin.Y, anchorEnd.Y,
            shadow.Left, shadow.Right, topLimit, bottomLimit, nearEdge, opensUpward,
            Math.Max(1, (_workArea.Width - 2 * marginX) / scale.DpiScaleX),
            Math.Max(1, availableHeight / scale.DpiScaleY));
    }

    private static void ApplyResources(TrayPanelWindow panel, TopBarSearchPalette palette, bool highContrast)
    {
        if (highContrast)
        {
            panel.Resources["Surface"] = SystemColors.WindowBrush;
            panel.Resources["Edge"] = panel.Resources["Ink"] = panel.Resources["SoftInk"] = SystemColors.WindowTextBrush;
            panel.Resources["Hover"] = SystemColors.ControlBrush;
            panel.Resources["FocusRing"] = SystemColors.HighlightBrush;
            return;
        }
        panel.Resources["Surface"] = FrozenBrush(palette.FallbackSurface);
        panel.Resources["Edge"] = FrozenBrush(palette.Border);
        panel.Resources["Ink"] = FrozenBrush(palette.Foreground);
        panel.Resources["SoftInk"] = FrozenBrush(palette.MutedForeground);
        panel.Resources["Hover"] = FrozenBrush(palette.HoverRowBackground);
        panel.Resources["FocusRing"] = FrozenBrush(palette.SelectionBrush);
    }

    private static SolidColorBrush FrozenBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static DockNativeMethods.NativePoint GetCursorPoint()
    {
        DockNativeMethods.GetCursorPos(out var cursor);
        return cursor;
    }

    private static bool TrayPanelElementContains(FrameworkElement element, DockNativeMethods.NativePoint cursor)
    {
        if (!element.IsLoaded || PresentationSource.FromVisual(element) is null) return false;
        var start = element.PointToScreen(new Point());
        var end = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
        return cursor.X >= start.X && cursor.X < end.X && cursor.Y >= start.Y && cursor.Y < end.Y;
    }

    private static IEnumerable<TrayPanelPresenter> FindPresenters(TrayPanelWindow panel)
    {
        foreach (var window in Application.Current?.Windows.OfType<Window>() ?? [])
        {
            if (window is TopBarWindow { TrayPresenter: { } presenter } && presenter.IsPanel(panel)) yield return presenter;
        }
    }

    private static void HandBackFocus(nint previous)
    {
        var usable = previous != 0 && DockNativeMethods.IsWindow(previous)
            && DockNativeMethods.IsWindowVisible(previous) && !DockNativeMethods.IsIconic(previous)
            && ShellSurfaceNativeMethods.ClassNameOf(previous) is not ("Shell_TrayWnd"
                or "Shell_SecondaryTrayWnd" or "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow");
        var target = usable ? previous : DockNativeMethods.GetShellWindow();
        if (target != 0) DockNativeMethods.SetForegroundWindow(target);
    }
}

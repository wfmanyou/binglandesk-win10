using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using BingLan.App.Dock;
using BingLan.App.Interop;
using BingLan.App.Services;
using BingLan.App.Taskbar;
using BingLan.App.Tray;
using BingLan.Core.Models;

namespace BingLan.App.Windows;

public partial class TopBarWindow
{
    private static bool _trayPanelWarmupAllowed;
    private TrayPanelPresenter? _trayPresenter;
    private bool HasOpenTrayPanel => _trayPresenter?.IsOpen == true;
    private bool NativeTraySupported => TrayOverflowController.IsSupported;

    internal TrayPanelPresenter? TrayPresenter => _trayPresenter;
    internal static bool CanShowTrayPanel => TrayPanelPresenter.IsSupported;
    internal nint ActiveMonitorHandle => (_appBar?.Monitor ?? _monitor)?.MonitorHandle ?? 0;

    internal static void EnableTrayPanelWarmup()
    {
        if (!CanShowTrayPanel) return;
        _trayPanelWarmupAllowed = true;
        if (Application.Current?.Windows.OfType<TopBarWindow>().Any(window => !window._closing
                && window._modules.TryGetValue(TopBarModuleKind.TrayOverflow, out var module) && module.IsLoaded) == true)
        {
            _ = TrayReader.WarmSnapshotAsync();
        }
    }

    private static bool IsTrayPanelWindow(nint handle) =>
        HwndSource.FromHwnd(handle)?.RootVisual is TrayPanelWindow { Owner: TopBarWindow or IceBlueDockWindow };

    internal bool TryOpenTrayForApplication()
    {
        if (_closing || !IsVisible
            || !_modules.TryGetValue(TopBarModuleKind.TrayOverflow, out var element)
            || element is not Button { IsLoaded: true, IsVisible: true } anchor)
        {
            return false;
        }
        if (!TrayNativeShell.IsFlyoverVisible) OpenNativeFlyoverUnder(anchor);
        return TrayNativeShell.IsFlyoverVisible;
    }

    internal nint ResolveTrayPanelForeground(nint current) =>
        _trayPresenter?.ResolveForeground(current) ?? current;

    private void AddTrayPanelModule(StackPanel modules)
    {
        if (!NativeTraySupported) return;
        var wasOpenOnPress = false;
        AddModule(TopBarModuleKind.TrayOverflow, modules, "托盘", () =>
        {
            var wasOpen = wasOpenOnPress;
            wasOpenOnPress = false;
            // 完全使用 Win10 原生折叠区：点击顶栏"托盘"直接展开/收起，不再打开自研托盘面板
            if (wasOpen || TrayNativeShell.IsFlyoverVisible)
            {
                TrayNativeShell.CloseFlyover();
                return;
            }
            if (_modules.TryGetValue(TopBarModuleKind.TrayOverflow, out var flyoutElement)
                && flyoutElement is Button flyoutAnchor)
            {
                OpenNativeFlyoverUnder(flyoutAnchor);
            }
        }, "\uE70E");
        if (ModuleText(TopBarModuleKind.TrayOverflow) is { } trayText)
        {
            ApplyIconTextModule(TopBarModuleKind.TrayOverflow, trayText,
                TopBarRules.EffectiveTrayIconOnly(_state) ? string.Empty : "托盘",
                CanShowTrayPanel ? "打开托盘" : "打开 Windows 托盘");
        }
        if (_modules.TryGetValue(TopBarModuleKind.TrayOverflow, out var trayButton))
        {
            trayButton.Loaded += static (_, _) =>
            {
                if (_trayPanelWarmupAllowed) _ = TrayReader.WarmSnapshotAsync();
            };
            trayButton.PreviewMouseLeftButtonDown += (_, _) =>
                wasOpenOnPress = CanShowTrayPanel ? HasOpenTrayPanel : TrayOverflowController.IsVisible;
            trayButton.MouseLeave += (_, _) => wasOpenOnPress = false;
        }
    }

    private void OpenNativeTrayOverflow()
    {
        CloseTrayPanel();
        _environment.OpenTrayOverflow();
    }

    /// <summary>把原生折叠区展开到顶栏"托盘"按钮旁。</summary>
    private void OpenNativeFlyoverUnder(Button anchor)
    {
        if (_closing || !IsVisible || !anchor.IsLoaded) return;
        // 顶栏句柄交给折叠区守卫：点击顶栏由本窗口开合逻辑处理，点击其他区域自动收起
        TrayNativeShell.FlyoverOwnerWindow = new WindowInteropHelper(this).Handle;
        var edgeY = _state.ShowAtBottom ? 0 : anchor.ActualHeight;
        var pt = anchor.PointToScreen(new Point(anchor.ActualWidth / 2, edgeY));
        TrayNativeShell.OpenNativeFlyoverAt(pt.X, pt.Y, _state.ShowAtBottom);
    }

    private void OpenTrayPanel(Button anchor, bool loadHiddenIcons = false)
    {
        if (_closing || !IsVisible || !anchor.IsLoaded || (_appBar?.Monitor ?? _monitor) is not { } monitor) return;
        var workArea = DockAppBarController.GetLiveWorkingArea(monitor);
        if (!workArea.HasArea) workArea = monitor.Bounds;
        _trayPresenter?.Close();
        TrayPanelPresenter? presenter = null;
        presenter = new TrayPanelPresenter(
            this,
            anchor,
            new Rect(workArea.Left, workArea.Top, workArea.Width, workArea.Height),
            _state.ShowAtBottom,
            ReferenceEquals(anchor.Parent, RightModules),
            ResolveTopBarPopupPalette,
            ApplyTrayPanelBackdrop,
            CloseFlyoutsBeforeOpening,
            loadHiddenIcons ? _environment.LoadHiddenTrayIconsAsync : null,
            OpenNativeTrayOverflow,
            () =>
            {
                if (ReferenceEquals(_trayPresenter, presenter)) _trayPresenter = null;
                UpdateForegroundTimerInterval();
            });
        _trayPresenter = presenter;
        presenter.Open();
    }

    private void ApplyTrayPanelBackdrop(bool allowBlur)
    {
        if (!allowBlur || _trayPresenter?.Panel is not { } panel) return;
        var look = ResolveSystemFlyoutLook(highContrast: false) with { AllowBackdropBlur = true };
        _ = new PopupGlassBackdrop(panel, panel.SurfaceCard, look);
    }

    private void CloseTrayPanel()
    {
        _trayPresenter?.Close();
        _trayPresenter = null;
    }

    private void CheckTrayPanelDismissal() => _trayPresenter?.CheckDismissal();
}

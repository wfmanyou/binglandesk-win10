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
using BingLan.App.TopBar;
using BingLan.Core.Dock;
using BingLan.Core.Models;
using BingLan.Core.TopBar;
using PixelRect = BingLan.Core.Dock.PixelRect;

namespace BingLan.App.Windows;

/// <summary>
/// Dock control center, styled after the floating-glass launcher card: WLAN picker,
/// Bluetooth entry, quick actions and gradient volume/brightness sliders. All state
/// comes from the same native bridges the top bar flyouts use.
/// </summary>
internal sealed class ControlCenterWindow : Window, IDisposable
{
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;

    [DllImport("gdi32.dll")]
    private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint window, nint region, bool redraw);

    [DllImport("dwmapi.dll")]
    private static extern int DwmEnableBlurBehindWindow(nint window, ref DwmBlurBehind blur);

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmBlurBehind
    {
        public int DwFlags;
        public int Enable;
        public nint Region;
        public int TransitionOnMaximized;
    }

    private readonly Window _owner;
    private readonly FrameworkElement _anchor;
    private readonly Func<DockEdge> _edge;
    private readonly Func<PixelRect> _dockBounds;
    private readonly Func<PixelRect> _workArea;
    private readonly Action<bool> _closed;
    private readonly Border _surface;
    private readonly DockGlassSurface _glass;
    private readonly TextBlock _wifiTitle;
    private readonly TextBlock _wifiDetail;
    private readonly TextBlock _wifiNotice;
    private readonly TextBlock _volumeValue;
    private readonly TextBlock _brightnessValue;
    private readonly Slider _volumeSlider;
    private readonly Slider _brightnessSlider;
    private readonly FrameworkElement _brightnessBlock;
    private readonly Border _muteButton;
    private readonly TextBlock _muteLabel;
    private readonly FrameworkElement _networkSection;
    private readonly StackPanel _wifiList = new();
    // 网络卡片图标槽：WLAN / 以太网图标随真实连接类型切换
    private readonly Grid _netIconSlot = new() { Width = 26, Height = 26 };
    // 声音区（移植自顶栏音量飞出）：静音图标槽 + 输出设备列表
    private readonly Grid _volumeMuteSlot = new() { Width = 30, Height = 30 };
    private readonly StackPanel _audioDeviceList = new();
    private bool _volumeMuted;
    private readonly DispatcherTimer _watchTimer;
    private HwndSource? _source;
    private TopBarNetworkSnapshot? _network;
    private double _estimatedHeight = 420;
    private bool _sizeSettled;
    private bool _explicitClose;
    private int _networkGeneration;
    private bool _applying;
    private bool _disposed;
    private bool _lastButtonDown;

    internal ControlCenterWindow(
        Window owner,
        FrameworkElement anchor,
        Func<DockEdge> edge,
        Func<PixelRect> dockBounds,
        Func<PixelRect> workArea,
        Func<DockGlass> glass,
        Action<bool> closed)
    {
        _owner = owner;
        _anchor = anchor;
        _edge = edge;
        _dockBounds = dockBounds;
        _workArea = workArea;
        _closed = closed;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Topmost = true;
        Width = 360;
        SizeToContent = SizeToContent.Height;
        if (owner.TryFindResource("UiFont") is FontFamily font)
        {
            FontFamily = font;
        }

        FloatingGlassPalette.Apply(Resources, glass(), AccessibilityThemeManager.IsHighContrastEnabled,
            launcher: true);
        if (!AccessibilityThemeManager.IsHighContrastEnabled)
        {
            // 灰黑色半透明毛玻璃：blur-behind（ACCENT 3）不带 tint，
            // 灰黑色由这层半透明表面提供，模糊的桌面从后面透出。
            // Alpha 0x8C≈55%：更透一点，模糊背景更明显
            var darkSurface = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString("#8C202226"));
            darkSurface.Freeze();
            Resources["FloatingGlassSurfaceBrush"] = darkSurface;
        }

        _wifiTitle = Label(12.5, FontWeights.Medium);
        _wifiDetail = Label(10.5, FontWeights.Normal, 0.72);
        _wifiNotice = Label(10.5, FontWeights.Normal, 0.72);
        _volumeValue = Label(10.5, FontWeights.Normal, 0.75);
        _brightnessValue = Label(10.5, FontWeights.Normal, 0.75);
        _volumeSlider = CreateGlassSlider("#66B7F0", "#EAF6FF");
        _brightnessSlider = CreateGlassSlider("#7FD9C0", "#F2FBF6");
        _volumeSlider.ValueChanged += OnVolumeChanged;
        _brightnessSlider.ValueChanged += OnBrightnessChanged;
        (_muteButton, _muteLabel) = CreateRoundAction("静音", "#3AA9A0", "切换系统静音", ToggleMute);
        _brightnessBlock = BuildSliderTile(
            "显示器亮度 · 实时调节", _brightnessSlider, _brightnessValue, new Thickness(0, 8, 0, 0));
        _networkSection = BuildNetworkSection();

        _surface = new Border
        {
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(14, 12, 14, 12),
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            Child = BuildContent()
        };
        // Match the launcher card: opaque ice-blue surface where the composition
        // backdrop is unavailable (Windows 10), glass tint where it is.
        _surface.SetResourceReference(BackgroundProperty, "FloatingGlassSurfaceBrush");
        _surface.SetResourceReference(BorderBrushProperty, "FloatingGlassBorderBrush");
        _surface.BorderThickness = new Thickness(1);
        Content = _surface;
        _glass = new DockGlassSurface(this, _surface, "FloatingGlassSurfaceBrush",
            "FloatingGlassBorderBrush", "FloatingGlassPanelBrush", fullTintOpacity: true);

        _watchTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background,
            (_, _) => WatchForOutsideClick(), Dispatcher);
        _watchTimer.Stop();

        SourceInitialized += (_, _) => OnSourceInitialized();
        SizeChanged += (_, _) =>
        {
            ApplyPlacement();
            ApplyWindowRegion();
        };
        Closed += (_, _) =>
        {
            _watchTimer.Stop();
            _glass.Dispose();
            _closed(_explicitClose);
        };
    }

    internal bool IsOpen => IsVisible;

    internal void Open()
    {
        if (_disposed || IsVisible || !_owner.IsVisible || !_anchor.IsLoaded) return;
        _lastButtonDown = ShellSurfaceNativeMethods.IsAnyMouseButtonPressed();
        // Estimate the window height before the WLAN list has data so the first frame
        // lands close to the final position; SizeToContent corrects it after layout.
        _surface.Measure(new Size(Width, double.PositiveInfinity));
        _estimatedHeight = Math.Max(200d, _surface.DesiredSize.Height + 160d);
        Show();
        _ = RefreshWifiAsync();
        _ = RefreshVolumeAsync();
        _ = RefreshBrightnessAsync();
    }

    internal new void Close()
    {
        if (!IsVisible) return;
        _explicitClose = true;
        CloseWindow();
    }

    public void Dispose()
    {
        if (_disposed) return;
        Close();
        _disposed = true;
    }

    private void CloseWindow()
    {
        _watchTimer.Stop();
        if (_source is not null)
        {
            _source.RemoveHook(PreventActivation);
            _source = null;
        }
        base.Close();
    }

    private void OnSourceInitialized()
    {
        _source = (HwndSource)PresentationSource.FromVisual(this)!;
        _source.AddHook(PreventActivation);
        var handle = _source.Handle;
        var style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GwlExStyle);
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GwlExStyle,
            (nint)((long)style | NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow));
        // Win10 毛玻璃：用 blur-behind（ACCENT 3）而不是亚克力（ACCENT 4）。
        // 亚克力的模糊层铺满矩形窗口且不响应圆角区域，圆角外会漏出直角模糊；
        // blur-behind 的模糊范围可以用 DwmEnableBlurBehindWindow 的区域参数裁成圆角
        //（灰黑色 tint 由 WPF 表面自绘，见构造函数）。
        _ = TaskbarNativeMethods.TrySetAccent(handle,
            TaskbarNativeMethods.AccentEnableBlurBehind, 0u);
        ApplyPlacement();
        ApplyWindowRegion();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsVisible) return;
            ApplyPlacement();
            ApplyWindowRegion();
            _watchTimer.Start();
        });
    }

    /// <summary>
    /// 把窗口裁成圆角矩形：SizeToContent 高度随 WLAN 列表变化，需在 SizeChanged 重设。
    /// 同时把 blur-behind 模糊层也裁成同样的圆角（模糊层不响应窗口区域 SetWindowRgn，
    /// 必须用 DwmEnableBlurBehindWindow 单独裁，否则圆角外仍有一圈直角模糊）。
    /// </summary>
    private void ApplyWindowRegion()
    {
        if (_source is null) return;
        var dpi = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice
            ?? System.Windows.Media.Matrix.Identity;
        var scale = Math.Max(1, dpi.M11);
        var radius = (int)Math.Round(18 * scale);
        var width = (int)Math.Ceiling((ActualWidth > 0 ? ActualWidth : Width) * scale);
        var height = (int)Math.Ceiling((ActualHeight > 0 ? ActualHeight : _estimatedHeight) * scale);
        if (width <= 0 || height <= 0) return;
        // SetWindowRgn 之后系统接管区域，DwmEnableBlurBehindWindow 需要独立区域
        _ = SetWindowRgn(_source.Handle, CreateRoundRectRgn(0, 0, width + 1, height + 1, radius, radius), true);
        var blur = new DwmBlurBehind
        {
            DwFlags = 1, // DWM_BB_ENABLE
            Enable = 1,
            Region = CreateRoundRectRgn(0, 0, width + 1, height + 1, radius, radius)
        };
        _ = DwmEnableBlurBehindWindow(_source.Handle, ref blur);
    }

    private nint PreventActivation(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WmMouseActivate)
        {
            handled = true;
            return MaNoActivate;
        }
        return 0;
    }

    private void ApplyPlacement()
    {
        if (_source is null) return;
        var height = ActualHeight > 0 ? ActualHeight : _estimatedHeight;
        var rect = CalculateScreenRect(ActualWidth > 0 ? ActualWidth : Width, height);
        if (_sizeSettled)
        {
            // A size-changing SetWindowPos resets SizeToContent to Manual, so after the
            // first frame only re-anchor the position and let WPF own the height.
            NativeMethods.SetWindowPos(_source.Handle, 0, rect.X, rect.Y, 0, 0,
                NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
            return;
        }
        _sizeSettled = true;
        NativeMethods.SetWindowPos(_source.Handle, 0, rect.X, rect.Y, rect.Width, rect.Height,
            NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
    }

    private (int X, int Y, int Width, int Height) CalculateScreenRect(double widthDip, double heightDip)
    {
        var scale = VisualTreeHelper.GetDpi(_owner);
        var work = _workArea();
        var dock = _dockBounds();
        if (!work.HasArea) work = dock;
        var width = Math.Max(1, (int)Math.Round(widthDip * scale.DpiScaleX));
        var height = Math.Max(1, (int)Math.Round(heightDip * scale.DpiScaleY));
        var anchor = _anchor.PointToScreen(
            new Point(_anchor.RenderSize.Width / 2d, _anchor.RenderSize.Height / 2d));
        var centerX = (int)Math.Round(anchor.X);
        var gap = (int)Math.Round(10d * scale.DpiScaleX);
        var x = centerX - width / 2;
        var y = dock.Top - gap - height;
        switch (_edge())
        {
            case DockEdge.Top:
                y = dock.Bottom + gap;
                break;
            case DockEdge.Left:
                x = dock.Right + gap;
                break;
            case DockEdge.Right:
                x = dock.Left - gap - width;
                break;
        }
        if (work.HasArea)
        {
            x = Math.Clamp(x, work.Left + 8, Math.Max(work.Left + 8, work.Right - width - 8));
            y = Math.Clamp(y, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - height - 8));
        }
        return (x, y, width, height);
    }

    private void WatchForOutsideClick()
    {
        if (!IsVisible) return;
        var down = ShellSurfaceNativeMethods.IsAnyMouseButtonPressed();
        var pressed = down && !_lastButtonDown;
        _lastButtonDown = down;
        if (!pressed) return;
        if (!DockNativeMethods.GetCursorPos(out var cursor)) return;
        if (Contains(_source?.Handle ?? 0, cursor)) return;
        if (Contains(new WindowInteropHelper(_owner).Handle, cursor)) return;
        _explicitClose = false;
        CloseWindow();
    }

    private static bool Contains(nint handle, DockNativeMethods.NativePoint point)
    {
        if (handle == 0 || !DockNativeMethods.GetWindowRect(handle, out var rect)) return false;
        return point.X >= rect.Left && point.X < rect.Right
            && point.Y >= rect.Top && point.Y < rect.Bottom;
    }

    // ---------------------------------------------------------------- content

    private UIElement BuildContent()
    {
        var root = new StackPanel();

        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 8) };
        var title = Label(14, FontWeights.SemiBold, 1, "控制中心");
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);
        root.Children.Add(header);

        root.Children.Add(BuildTopTiles());
        // _networkSection 在构造函数中已通过 BuildNetworkSection() 初始化（去掉链接版）
        root.Children.Add(_networkSection);
        // 声音区：移植自顶栏音量飞出（静音 + 主音量滑条 + 输出设备切换）
        root.Children.Add(BuildVolumeSection());
        // _brightnessBlock 在构造函数中已初始化
        root.Children.Add(_brightnessBlock);
        return root;
    }

    private UIElement BuildConnectionRow()
    {
        // 与 MacDock DrawMainView 中 y=14, y=64, y=114 三枚胶囊对齐
        var panel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 0, 6) };

        // Wi-Fi 胶囊（参考 MacDock 左上第一枚液态玻璃胶囊）
        var wifiCapsule = new Border
        {
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 0, 4),
            Cursor = Cursors.Hand
        };
        wifiCapsule.SetResourceReference(BackgroundProperty, "FloatingGlassControlBrush");
        var wifiRow = new Grid();
        wifiRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        wifiRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        wifiRow.Children.Add(CircleGlyph("#2E7DFF", WifiGlyph, 24, 12));
        var wifiTexts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        wifiTexts.Children.Add(Label(12, FontWeights.SemiBold, 1, "WLAN"));
        wifiTexts.Children.Add(_wifiTitle);
        Grid.SetColumn(wifiTexts, 1);
        wifiRow.Children.Add(wifiTexts);
        wifiCapsule.Child = wifiRow;
        wifiCapsule.MouseEnter += (_, _) => wifiCapsule.SetResourceReference(BackgroundProperty, "FloatingGlassHoverBrush");
        wifiCapsule.MouseLeave += (_, _) => wifiCapsule.SetResourceReference(BackgroundProperty, "FloatingGlassControlBrush");
        wifiCapsule.MouseLeftButtonUp += (_, e) => { e.Handled = true; ToggleNetworkSection(); };
        panel.Children.Add(wifiCapsule);

        // 蓝牙胶囊（目前点击打开蓝牙设置；后续可加真实蓝牙枚举）
        var btCapsule = new Border
        {
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 0, 4),
            Cursor = Cursors.Hand
        };
        btCapsule.SetResourceReference(BackgroundProperty, "FloatingGlassControlBrush");
        var btRow = new Grid();
        btRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        btRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        btRow.Children.Add(CircleGlyph("#2E7DFF", BluetoothGlyph, 24, 12));
        var btTexts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        btTexts.Children.Add(Label(12, FontWeights.SemiBold, 1, "蓝牙"));
        btTexts.Children.Add(Label(10, FontWeights.Normal, 0.62, "点击打开蓝牙设置"));
        Grid.SetColumn(btTexts, 1);
        btRow.Children.Add(btTexts);
        btCapsule.Child = btRow;
        btCapsule.MouseEnter += (_, _) => btCapsule.SetResourceReference(BackgroundProperty, "FloatingGlassHoverBrush");
        btCapsule.MouseLeave += (_, _) => btCapsule.SetResourceReference(BackgroundProperty, "FloatingGlassControlBrush");
        btCapsule.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            Close();
            ShellSurfaceService.OpenSystemSettings("ms-settings:bluetooth");
        };
        panel.Children.Add(btCapsule);

        return panel;
    }

    private UIElement BuildQuickActionsRow()
    {
        // 参考 MacDock 快捷控制行：静音 + 夜览 + 截屏三枚圆形按钮
        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var action1 = CreateRoundAction("静音", "#3AA9A0", "切换系统静音", ToggleMute).Button;
        var action2 = CreateRoundAction("夜览", "#E8A33D", "打开 Windows 夜间模式设置", () =>
        {
            Close();
            ShellSurfaceService.OpenSystemSettings("ms-settings:nightlight");
        }).Button;
        var action3 = CreateRoundAction("截屏", "#34A853", "打开 Windows 截图工具", () =>
        {
            Close();
            ShellSurfaceService.OpenSystemSettings("ms-screenclip:");
        }).Button;

        StackPanel MakeOrbCell(FrameworkElement element, string caption)
        {
            var cell = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var label = new TextBlock
            {
                Text = caption,
                FontSize = 9.5,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0)
            };
            cell.Children.Add(element);
            cell.Children.Add(label);
            return cell;
        }

        row.Children.Add(MakeOrbCell(action1, "静音"));
        Grid.SetColumn(MakeOrbCell(action2, "夜览"), 2);
        row.Children.Add(MakeOrbCell(action2, "夜览"));
        Grid.SetColumn(MakeOrbCell(action3, "截屏"), 4);
        row.Children.Add(MakeOrbCell(action3, "截屏"));
        return row;
    }

    private UIElement BuildCrystalOrbRow()
    {
        // 参考 MacDock 中 4 枚圆形水晶按钮（深色/勿扰/小组件/纯净桌面）
        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Border CreateCrystalOrb(string color, string caption, Action action)
        {
            var circle = new Border
            {
                Width = 38, Height = 38,
                CornerRadius = new CornerRadius(19),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)),
                Cursor = Cursors.Hand,
                Opacity = 0.92
            };
            circle.MouseEnter += (_, _) => circle.Opacity = 1;
            circle.MouseLeave += (_, _) => circle.Opacity = 0.92;
            circle.MouseLeftButtonUp += (_, e) => { e.Handled = true; action(); };
            var cell = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            cell.Children.Add(circle);
            cell.Children.Add(new TextBlock
            {
                Text = caption, FontSize = 9.5, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0)
            });
            return circle;
        }

        var orb1 = CreateCrystalOrb("#1A1A1A", "深色", () =>
        {
            Close();
            ShellSurfaceService.OpenSystemSettings("ms-settings:personalization-colors");
        });
        var orb2 = CreateCrystalOrb("#7C3AED", "勿扰", () =>
        {
            Close();
            ShellSurfaceService.OpenSystemSettings("ms-settings:quiethours");
        });
        var orb3 = CreateCrystalOrb("#10B981", "小组件", () =>
        {
            Close();
            ShellSurfaceService.OpenSystemSettings("ms-settings:widgets");
        });
        var orb4 = CreateCrystalOrb("#F59E0B", "电源模式", () =>
        {
            Close();
            ShellSurfaceService.OpenSystemSettings("ms-settings:battery");
        });

        StackPanel OrbCell(Border circle, string caption)
        {
            var cell = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            cell.Children.Add(circle);
            cell.Children.Add(new TextBlock
            {
                Text = caption, FontSize = 9.5, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0)
            });
            return cell;
        }

        Grid.SetColumn(OrbCell(orb1, "深色"), 0);
        Grid.SetColumn(OrbCell(orb2, "勿扰"), 2);
        Grid.SetColumn(OrbCell(orb3, "小组件"), 4);
        Grid.SetColumn(OrbCell(orb4, "电源模式"), 6);
        row.Children.Add(OrbCell(orb1, "深色"));
        row.Children.Add(OrbCell(orb2, "勿扰"));
        row.Children.Add(OrbCell(orb3, "小组件"));
        row.Children.Add(OrbCell(orb4, "电源模式"));
        return row;
    }

    private UIElement BuildTopTiles()
    {
        var tiles = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var networkTile = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(8, 6, 8, 6)
        };
        networkTile.SetResourceReference(BackgroundProperty, "FloatingGlassControlBrush");
        var networkPanel = new StackPanel();
        networkPanel.Children.Add(BuildNetworkHeaderRow());
        var detail = new StackPanel { Margin = new Thickness(34, 0, 4, 4) };
        detail.Children.Add(_wifiTitle);
        detail.Children.Add(_wifiDetail);
        networkPanel.Children.Add(detail);
        networkTile.Child = networkPanel;
        Grid.SetColumn(networkTile, 0);
        tiles.Children.Add(networkTile);

        var quick = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(8, 6, 8, 6)
        };
        quick.SetResourceReference(BackgroundProperty, "FloatingGlassControlBrush");
        var actions = new StackPanel();
        actions.Children.Add(BuildActionRow(_muteButton, CreateRoundAction("设置", "#8B5CF6",
            "打开 Windows 设置", () =>
            {
                Close();
                ShellSurfaceService.OpenSystemSettings("ms-settings:");
            }).Button));
        actions.Children.Add(BuildActionRow(CreateRoundAction("截屏", "#34A853",
            "打开 Windows 截图工具", () =>
            {
                Close();
                ShellSurfaceService.OpenSystemSettings("ms-screenclip:");
            }).Button, CreateRoundAction("蓝牙", "#2E7DFF",
            "打开 Windows 蓝牙设置", () =>
            {
                Close();
                ShellSurfaceService.OpenSystemSettings("ms-settings:bluetooth");
            }).Button));
        quick.Child = actions;
        Grid.SetColumn(quick, 2);
        tiles.Children.Add(quick);
        return tiles;
    }

    private Grid BuildActionRow(FrameworkElement left, FrameworkElement right)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        left.HorizontalAlignment = HorizontalAlignment.Center;
        right.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        row.Children.Add(left);
        row.Children.Add(right);
        return row;
    }

    private FrameworkElement BuildNetworkSection()
    {
        // 紧凑版 WLAN 列表，去掉"刷新"和"网络和 Internet 设置"链接（参考 MacDock WLAN 面板）
        var block = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        var listCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(6, 4, 6, 4)
        };
        listCard.SetResourceReference(BackgroundProperty, "FloatingGlassControlBrush");
        _wifiNotice.Margin = new Thickness(4, 2, 4, 2);
        _wifiNotice.Visibility = Visibility.Collapsed;
        listCard.Child = new StackPanel
        {
            Children =
            {
                _wifiNotice,
                new ScrollViewer
                {
                    Content = _wifiList,
                    MaxHeight = 148,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Focusable = false
                }
            }
        };
        block.Children.Add(listCard);
        return block;
    }

    private FrameworkElement BuildSliderTile(string caption, Slider slider, TextBlock value, Thickness margin)
    {
        var tile = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = margin
        };
        tile.SetResourceReference(BackgroundProperty, "FloatingGlassControlBrush");
        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 6) };
        var label = Label(11, FontWeights.Medium, 0.85, caption);
        label.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(label);
        value.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(value, System.Windows.Controls.Dock.Right);
        header.Children.Add(value);
        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(slider);
        tile.Child = panel;
        return tile;
    }

    /// <summary>
    /// 声音区（移植自顶栏音量飞出）：静音切换 + 主音量渐变滑条 + 输出设备列表（点击切换默认设备）。
    /// </summary>
    private FrameworkElement BuildVolumeSection()
    {
        var tile = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 8, 0, 0)
        };
        tile.SetResourceReference(BackgroundProperty, "FloatingGlassControlBrush");

        var header = new DockPanel { Margin = new Thickness(2, 0, 2, 6) };
        var caption = Label(11, FontWeights.Medium, 0.85, "声音");
        caption.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(caption);
        _volumeValue.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(_volumeValue, System.Windows.Controls.Dock.Right);
        header.Children.Add(_volumeValue);

        var masterRow = new Grid { Margin = new Thickness(2, 0, 2, 4) };
        masterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        masterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var muteButton = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Cursor = Cursors.Hand,
            Child = _volumeMuteSlot,
            Margin = new Thickness(0, 0, 8, 0),
            Background = Brushes.Transparent
        };
        System.Windows.Automation.AutomationProperties.SetName(muteButton, "切换系统静音");
        muteButton.MouseLeftButtonUp += (_, e) => { e.Handled = true; ToggleMute(); };
        Grid.SetColumn(muteButton, 0);
        masterRow.Children.Add(muteButton);
        Grid.SetColumn(_volumeSlider, 1);
        masterRow.Children.Add(_volumeSlider);

        var deviceHeader = Label(11, FontWeights.Medium, 0.85, "输出设备");
        deviceHeader.Margin = new Thickness(2, 6, 2, 2);

        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(masterRow);
        panel.Children.Add(deviceHeader);
        panel.Children.Add(_audioDeviceList);
        tile.Child = panel;
        return tile;
    }

    private void UpdateVolumeMuteVisual(bool muted)
    {
        if (_volumeMuted == muted && _volumeMuteSlot.Children.Count > 0) return;
        _volumeMuted = muted;
        _volumeMuteSlot.Children.Clear();
        _volumeMuteSlot.Children.Add(CircleGlyph("#3AA9A0",
            muted ? SpeakerMutedGlyph : SpeakerGlyph, 30, 15));
    }

    private void RebuildAudioDeviceList(TopBarAudioSnapshot snapshot)
    {
        _audioDeviceList.Children.Clear();
        if (!snapshot.Available || snapshot.Devices.Count == 0)
        {
            _audioDeviceList.Children.Add(Label(10.5, FontWeights.Normal, 0.55, "没有可用的输出设备"));
            return;
        }
        foreach (var device in snapshot.Devices)
        {
            _audioDeviceList.Children.Add(BuildAudioDeviceRow(device));
        }
    }

    private UIElement BuildAudioDeviceRow(TopBarAudioDevice device)
    {
        var grid = new Grid { Margin = new Thickness(2, 1, 2, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = CircleGlyph(device.IsDefault ? "#66B7F0" : "#7A8A99",
            LooksLikeHeadphone(device.Name) ? HeadphoneGlyph : SpeakerGlyph, 20, 10);
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);
        var name = Label(11.5, FontWeights.Normal, device.IsDefault ? 1 : 0.82, device.Name);
        name.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);
        if (device.IsDefault)
        {
            var check = Label(10.5, FontWeights.Normal, 0.75, "使用中");
            check.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(check, 2);
            grid.Children.Add(check);
        }
        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4, 3, 4, 3),
            Margin = new Thickness(0, 1, 0, 1),
            Background = Brushes.Transparent,
            Cursor = device.IsDefault ? Cursors.Arrow : Cursors.Hand,
            Child = grid
        };
        System.Windows.Automation.AutomationProperties.SetName(row, $"切换输出设备 {device.Name}");
        row.MouseEnter += (_, _) =>
        {
            if (!device.IsDefault) row.SetResourceReference(BackgroundProperty, "FloatingGlassHoverBrush");
        };
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += async (_, e) =>
        {
            if (device.IsDefault) return;
            e.Handled = true;
            SetWifiNotice($"正在切换到 {device.Name}…");
            var switched = await Task.Run(() => TopBarSystemInfo.SetDefaultOutputDevice(device.Id));
            if (_disposed) return;
            if (!switched)
            {
                SetWifiNotice("切换未成功，请重试");
                return;
            }
            SetWifiNotice(null);
            await RefreshVolumeAsync();
        };
        return row;
    }

    private static bool LooksLikeHeadphone(string name) =>
        name.Contains("耳机", StringComparison.OrdinalIgnoreCase)
        || name.Contains("headphone", StringComparison.OrdinalIgnoreCase)
        || name.Contains("headset", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 网络卡片头行（移植自顶栏网络飞出）：图标随连接类型切换（WLAN / 以太网），
    /// 详情由 ApplyNetwork 写入（信号 / 链路速度 / IPv4 地址）。点击展开下方 WLAN 列表。
    /// </summary>
    private FrameworkElement BuildNetworkHeaderRow()
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _netIconSlot.Children.Add(CircleGlyph("#2E7DFF", WifiGlyph, 26, 13));
        grid.Children.Add(_netIconSlot);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(Label(12.5, FontWeights.Medium, 1, "网络"));
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        var row = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(4, 4, 4, 4),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = grid
        };
        row.MouseEnter += (_, _) => row.SetResourceReference(BackgroundProperty, "FloatingGlassHoverBrush");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ToggleNetworkSection();
        };
        return row;
    }

    private FrameworkElement CircleGlyph(string circleColor, string glyph, double size, double glyphSize)
    {
        var circle = new System.Windows.Shapes.Ellipse
        {
            Width = size,
            Height = size,
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(circleColor))
        };
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(glyph),
            Stroke = Brushes.White,
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = glyphSize,
            Height = glyphSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        return new Grid { Width = size, Height = size, Children = { circle, path } };
    }

    private (Border Button, TextBlock Label) CreateRoundAction(
        string caption, string color, string automationName, Action action)
    {
        var label = new TextBlock
        {
            Text = caption,
            FontSize = 10,
            FontWeight = FontWeights.Medium,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };
        var circle = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(20),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)),
            Child = label,
            Cursor = Cursors.Hand,
            Opacity = 0.92
        };
        System.Windows.Automation.AutomationProperties.SetName(circle, automationName);
        System.Windows.Automation.AutomationProperties.SetHelpText(circle, automationName);
        circle.MouseEnter += (_, _) => circle.Opacity = 1;
        circle.MouseLeave += (_, _) => circle.Opacity = 0.92;
        circle.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            action();
        };
        return (circle, label);
    }

    private Border CreateLink(string text, string automationName, Action action, double leftMargin = 2)
    {
        var label = Label(11, FontWeights.Normal, 0.75, text);
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(5, 2, 5, 2),
            Margin = new Thickness(leftMargin, 0, 0, 0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = label
        };
        System.Windows.Automation.AutomationProperties.SetName(border, automationName);
        border.MouseEnter += (_, _) => label.Opacity = 1;
        border.MouseLeave += (_, _) => label.Opacity = 0.75;
        border.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            action();
        };
        return border;
    }

    private Slider CreateGlassSlider(string gradientFrom, string gradientTo)
    {
        const string templateXaml = """
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Slider">
                <Grid Background="Transparent">
                    <Border Height="18" CornerRadius="9" Background="#26FFFFFF" VerticalAlignment="Center" />
                    <Track x:Name="PART_Track" Height="18" VerticalAlignment="Center">
                        <Track.DecreaseRepeatButton>
                            <RepeatButton Command="Slider.DecreaseLarge" Focusable="False" IsTabStop="False">
                                <RepeatButton.Template>
                                    <ControlTemplate TargetType="RepeatButton">
                                        <Border Height="18" CornerRadius="9">
                                            <Border.Background>
                                                {0}
                                            </Border.Background>
                                        </Border>
                                    </ControlTemplate>
                                </RepeatButton.Template>
                            </RepeatButton>
                        </Track.DecreaseRepeatButton>
                        <Track.IncreaseRepeatButton>
                            <RepeatButton Command="Slider.IncreaseLarge" Focusable="False" IsTabStop="False">
                                <RepeatButton.Template>
                                    <ControlTemplate TargetType="RepeatButton">
                                        <Border Background="Transparent" />
                                    </ControlTemplate>
                                </RepeatButton.Template>
                            </RepeatButton>
                        </Track.IncreaseRepeatButton>
                        <Track.Thumb>
                            <Thumb Width="20" Height="20" Focusable="False">
                                <Thumb.Template>
                                    <ControlTemplate TargetType="Thumb">
                                        <Ellipse Fill="#FFFFFF" Stroke="#99FFFFFF" StrokeThickness="1" />
                                    </ControlTemplate>
                                </Thumb.Template>
                            </Thumb>
                        </Track.Thumb>
                    </Track>
                </Grid>
            </ControlTemplate>
            """;
        var gradient = $"<LinearGradientBrush StartPoint=\"0,0\" EndPoint=\"1,0\">" +
            $"<GradientStop Color=\"#FF{gradientFrom.TrimStart('#')}\" Offset=\"0\"/>" +
            $"<GradientStop Color=\"#FF{gradientTo.TrimStart('#')}\" Offset=\"1\"/></LinearGradientBrush>";
        var template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
            templateXaml.Replace("{0}", gradient).Replace("{{", "{").Replace("}}", "}"));
        return new Slider
        {
            Minimum = 0,
            Maximum = 100,
            SmallChange = 1,
            LargeChange = 10,
            IsMoveToPointEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0),
            Template = template
        };
    }

    private const string WifiGlyph =
        "M2.5,8.5 A 11,11 0 0 1 20.5,8.5 M6,12.5 A 6.5,6.5 0 0 1 17,12.5 M9.3,16 A 1.4,1.4 0 1 0 9.31,16";
    private const string BluetoothGlyph =
        "M 9,2.5 L 9,17.5 M 9,2.5 L 13.6,6.6 L 4.6,14.4 M 9,17.5 L 13.6,13.4 L 4.6,5.6";
    private const string EthernetGlyph =
        "M4 8 H20 V13 H4 Z M8 13 V16.5 M12 13 V16.5 M16 13 V16.5";
    private const string SpeakerGlyph =
        "M5 9 H9 L14 5 V15 L9 11 H5 Z M17 8 A 5,5 0 0 1 17 14";
    private const string SpeakerMutedGlyph =
        "M5 9 H9 L14 5 V15 L9 11 H5 Z M17 8.5 L22 13.5 M22 8.5 L17 13.5";
    private const string HeadphoneGlyph =
        "M3.5 12 A 8.5,8.5 0 0 1 20.5 12 M3.5 12 V17 M20.5 12 V17";

    private TextBlock Label(double size, FontWeight weight, double opacity = 1, string text = "")
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = weight,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "FloatingGlassInkBrush");
        block.Opacity = opacity;
        return block;
    }

    // ---------------------------------------------------------------- state

    private void ToggleNetworkSection()
    {
        _networkSection.Visibility = _networkSection.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ToggleMute()
    {
        _ = ToggleMuteAsync();
    }

    private async Task ToggleMuteAsync()
    {
        var muted = _muteLabel.Text == "取消静音";
        var applied = await Task.Run(() => TopBarSystemInfo.SetMasterMute(!muted));
        if (applied) await RefreshVolumeAsync();
    }

    private async Task RefreshWifiAsync()
    {
        var generation = ++_networkGeneration;
        _wifiDetail.Text = "正在读取…";
        TopBarNetworkSnapshot snapshot;
        try
        {
            snapshot = await Task.Run(TopBarWifiInterop.ReadNetworkSnapshot);
        }
        catch (Exception)
        {
            snapshot = TopBarNetworkSnapshot.Disconnected;
        }
        if (_disposed || generation != _networkGeneration) return;
        ApplyNetwork(snapshot);
    }

    private async Task ScanWifiAsync()
    {
        var snapshot = _network;
        if (snapshot is not { HasWifiInterface: true } || snapshot.InterfaceGuid == Guid.Empty) return;
        var generation = ++_networkGeneration;
        SetWifiNotice("正在扫描附近的 WLAN…");
        var started = await Task.Run(() => TopBarWifiInterop.TriggerScan(snapshot.InterfaceGuid));
        if (_disposed || generation != _networkGeneration) return;
        if (!started)
        {
            SetWifiNotice("扫描请求未成功，请稍后重试");
            return;
        }
        await Task.Delay(1500);
        if (_disposed || generation != _networkGeneration) return;
        var refreshed = await Task.Run(TopBarWifiInterop.ReadNetworkSnapshot);
        if (_disposed || generation != _networkGeneration) return;
        ApplyNetwork(refreshed);
    }

    private void ApplyNetwork(TopBarNetworkSnapshot snapshot)
    {
        _network = snapshot;
        // 图标随连接类型切换：有线 → 以太网插头，无线 → WLAN 弧线
        _netIconSlot.Children.Clear();
        _netIconSlot.Children.Add(CircleGlyph("#2E7DFF",
            snapshot.IsConnected && !snapshot.IsWireless ? EthernetGlyph : WifiGlyph, 26, 13));
        _wifiTitle.Text = snapshot.IsConnected
            ? snapshot.ConnectionTitle
            : snapshot.HasWifiInterface ? "WLAN 未连接" : "没有 WLAN 适配器";
        var detail = new List<string>();
        if (snapshot.IsConnected)
        {
            if (snapshot.IsWireless && snapshot.SignalQuality is { } quality) detail.Add($"信号 {quality}%");
            // 顶栏网络飞出同款详情：链路速度 + IPv4 地址（有线连接的主要信息）
            if (TopBarControlRules.FormatLinkSpeed(snapshot.LinkSpeedBitsPerSecond) is { } speed) detail.Add(speed);
            if (!string.IsNullOrWhiteSpace(snapshot.Ipv4Address)) detail.Add(snapshot.Ipv4Address);
            if (detail.Count == 0 && !string.IsNullOrWhiteSpace(snapshot.AdapterName)) detail.Add(snapshot.AdapterName);
        }
        else
        {
            detail.Add(snapshot.HasWifiInterface ? "选择下面的网络进行连接" : "这台设备没有可用的无线网卡");
        }
        _wifiDetail.Text = string.Join(" · ", detail);
        SetWifiNotice(snapshot.WifiListAccessDenied
            ? "系统未开放位置权限，无法列出附近网络"
            : null);

        _wifiList.Children.Clear();
        var networks = snapshot.AvailableNetworks
            .Where(network => network.IsSaved || network.IsConnected)
            .Concat(snapshot.AvailableNetworks.Where(network => !network.IsSaved && !network.IsConnected))
            .Take(8)
            .ToArray();
        if (networks.Length == 0)
        {
            _wifiList.Children.Add(Label(11, FontWeights.Normal, 0.55,
                snapshot.HasWifiInterface ? "附近没有可用的网络" : "没有可连接的网络"));
            return;
        }
        foreach (var network in networks)
        {
            _wifiList.Children.Add(BuildNetworkRow(snapshot, network));
        }
    }

    private UIElement BuildNetworkRow(TopBarNetworkSnapshot snapshot, TopBarWifiNetwork network)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = CircleGlyph("#2E7DFF", WifiGlyph, 20, 10);
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);
        var name = Label(12, FontWeights.Medium, network.IsConnected ? 1 : 0.9, network.Ssid);
        name.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);
        var status = Label(10, FontWeights.Normal, 0.62);
        status.Text = network.IsConnected
            ? "已连接"
            : network.ProfileName is not null
                ? $"已保存 · 信号 {network.SignalQuality}%"
                : "需要密码 · 打开设置";
        status.VerticalAlignment = VerticalAlignment.Center;
        status.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(status, 2);
        grid.Children.Add(status);
        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4, 3, 4, 3),
            Margin = new Thickness(0, 1, 0, 1),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = grid
        };
        System.Windows.Automation.AutomationProperties.SetName(row,
            network.IsConnected ? $"{network.Ssid} 已连接" : $"连接到 {network.Ssid}");
        row.MouseEnter += (_, _) => row.SetResourceReference(BackgroundProperty, "FloatingGlassHoverBrush");
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            await ConnectAsync(snapshot, network);
        };
        return row;
    }

    private async Task ConnectAsync(TopBarNetworkSnapshot snapshot, TopBarWifiNetwork network)
    {
        if (network.IsConnected) return;
        if (network.ProfileName is not { Length: > 0 } profile || snapshot.InterfaceGuid == Guid.Empty)
        {
            // Networks without a saved profile need the Windows credential UI.
            Close();
            ShellSurfaceService.OpenSystemSettings("ms-settings:network-wifi");
            return;
        }
        var generation = ++_networkGeneration;
        SetWifiNotice($"正在连接到 {network.Ssid}…");
        var started = await Task.Run(() => TopBarWifiInterop.ConnectSavedProfile(snapshot.InterfaceGuid, profile));
        if (_disposed || generation != _networkGeneration) return;
        if (!started)
        {
            SetWifiNotice("连接请求未成功，请重试或打开网络设置");
            return;
        }
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await Task.Delay(700);
            if (_disposed || generation != _networkGeneration) return;
            var refreshed = await Task.Run(TopBarWifiInterop.ReadNetworkSnapshot);
            if (_disposed || generation != _networkGeneration) return;
            ApplyNetwork(refreshed);
            if (refreshed.IsConnected && refreshed.CurrentSsid == network.Ssid)
            {
                SetWifiNotice(null);
                return;
            }
            SetWifiNotice(attempt < 4 ? $"正在连接到 {network.Ssid}…" : "连接未完成，请重试或打开网络设置");
        }
    }

    private void SetWifiNotice(string? text)
    {
        _wifiNotice.Text = text ?? string.Empty;
        _wifiNotice.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task RefreshVolumeAsync()
    {
        var snapshot = await Task.Run(TopBarSystemInfo.ReadAudioSnapshot);
        if (_disposed) return;
        _applying = true;
        try
        {
            if (snapshot.Available)
            {
                _volumeSlider.Value = snapshot.MasterPercent;
                _volumeValue.Text = snapshot.MasterMuted ? "已静音" : $"音量 {snapshot.MasterPercent}%";
                _volumeSlider.IsEnabled = true;
            }
            else
            {
                _volumeValue.Text = "音量 不可用";
                _volumeSlider.IsEnabled = false;
            }
            _muteLabel.Text = snapshot.Available && snapshot.MasterMuted ? "取消静音" : "静音";
            UpdateVolumeMuteVisual(snapshot.Available && snapshot.MasterMuted);
        }
        finally
        {
            _applying = false;
        }
        RebuildAudioDeviceList(snapshot);
    }

    private async void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_applying) return;
        var percent = (int)Math.Round(e.NewValue);
        _volumeValue.Text = $"音量 {percent}%";
        var applied = await Task.Run(() => TopBarSystemInfo.SetMasterVolume(percent));
        if (applied && _muteLabel.Text == "取消静音") _muteLabel.Text = "静音";
    }

    private async Task RefreshBrightnessAsync()
    {
        var snapshot = await Task.Run(TopBarPowerInterop.ReadBatterySnapshot);
        if (_disposed) return;
        _brightnessBlock.Visibility = snapshot.BrightnessSupported ? Visibility.Visible : Visibility.Collapsed;
        if (!snapshot.BrightnessSupported) return;
        _applying = true;
        try
        {
            _brightnessSlider.Value = snapshot.BrightnessPercent;
            _brightnessValue.Text = $"亮度 {snapshot.BrightnessPercent}%";
        }
        finally
        {
            _applying = false;
        }
    }

    private async void OnBrightnessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_applying) return;
        var percent = (int)Math.Round(e.NewValue);
        _brightnessValue.Text = $"亮度 {percent}%";
        // Drag fires many changes; the IOCTL writes are cheap and order-preserving.
        _ = await Task.Run(() => TopBarPowerInterop.SetBuiltInBrightness(percent));
    }
}

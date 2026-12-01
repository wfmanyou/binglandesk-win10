using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BingLan.App.Dock;
using BingLan.App.Interop;
using BingLan.Core.Dock;
using PixelRect = BingLan.Core.Dock.PixelRect;

namespace BingLan.App.Windows;

internal sealed class DockWindowPreview : IDisposable
{
    private const int WmMouseActivate = 0x0021;
    private const int WmLeftButtonUp = 0x0202;
    private const int WmClose = 0x0010;
    private const int MaNoActivate = 3;
    private const int SwMaximize = 3;
    private const long WsExNoActivate = 0x08000000L;
    private const long WsExToolWindow = 0x00000080L;
    private const int GwlExStyle = -20;
    private static readonly TimeSpan HoverDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan LeaveDelay = TimeSpan.FromMilliseconds(220);

    private readonly Window _owner;
    private readonly Func<UIElement, DockItem?> _resolveItem;
    private readonly Func<DockEdge> _edge;
    private readonly Func<PixelRect> _dockBounds;
    private readonly Func<PixelRect> _workArea;
    private readonly Action<WindowCommandResult>? _report;
    private readonly DispatcherTimer _hoverTimer;
    private readonly DispatcherTimer _watchTimer;
    private readonly Popup _popup = new();
    private readonly Border _card;
    private readonly ScrollViewer _scroller;
    private readonly StackPanel _cardsPanel = new() { Orientation = Orientation.Horizontal };
    private TextBlock _headerTitle = null!;
    private TextBlock _headerCount = null!;
    private readonly Brush _surfaceBrush;
    private readonly Brush _borderBrush;
    private readonly Brush _inkBrush;
    private readonly Style? _buttonStyle;
    private readonly List<PreviewCard> _cards = [];
    private double _windowTileWidth = 380d;
    private nint[] _sourceHandles = [];
    private UIElement? _pendingAnchor;
    private UIElement? _anchor;
    private UIElement? _toolTipSuppressed;
    private bool _toolTipWasEnabled;
    private HwndSource? _popupSource;
    private DateTimeOffset _lastPointerInside = DateTimeOffset.UtcNow;
    private int _tick;
    private long _generation;
    private bool _open;
    private bool _disposed;
    private bool _renderingHookActive;
    private EventHandler? _showAfterStableHandler;
    private int _renderingFrames;

    internal DockWindowPreview(
        Window owner,
        Func<UIElement, DockItem?> resolveItem,
        Func<DockEdge> edge,
        Func<PixelRect> dockBounds,
        Func<PixelRect> workArea,
        Action<WindowCommandResult>? report = null)
    {
        _owner = owner;
        _resolveItem = resolveItem;
        _edge = edge;
        _dockBounds = dockBounds;
        _workArea = workArea;
        _report = report;
        _surfaceBrush = ResourceBrush(owner, "DockSurfaceBrush", SystemColors.WindowBrush);
        _borderBrush = ResourceBrush(owner, "DockSurfaceBorderBrush", SystemColors.WindowFrameBrush);
        _inkBrush = ResourceBrush(owner, "DockRunningDotBrush", SystemColors.WindowTextBrush);
        _buttonStyle = owner.TryFindResource("DockItemButtonStyle") as Style;
        _scroller = new ScrollViewer
        {
            Content = _cardsPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false
        };
        _scroller.ScrollChanged += (_, _) => UpdateThumbnailVisibility();
        _card = new Border
        {
            Background = _surfaceBrush,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6),
            Width = 380,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            Child = BuildContent()
        };
        if (owner.TryFindResource("UiFont") is FontFamily font)
        {
            TextElement.SetFontFamily(_card, font);
        }
        _card.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!e.Handled) Close();
        };
        _card.ContextMenuOpening += (_, e) => e.Handled = true;
        _popup = new Popup
        {
            PlacementTarget = owner,
            Placement = PlacementMode.Custom,
            StaysOpen = true,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.None,
            Child = _card,
            CustomPopupPlacementCallback = new CustomPopupPlacementCallback((popupSize, targetSize, offset) =>
                new[] { new CustomPopupPlacement(CalculatePlacement(popupSize), PopupPrimaryAxis.None) })
        };
        _popup.Opened += OnPopupOpened;
        _popup.Closed += OnPopupClosed;
        _hoverTimer = new DispatcherTimer(HoverDelay, DispatcherPriority.Input, (_, _) => OpenPending(), owner.Dispatcher);
        _hoverTimer.Stop();
        _watchTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_, _) => Watch(), owner.Dispatcher);
        _watchTimer.Stop();
    }

    internal void Hover(UIElement anchor)
    {
        if (_disposed || !_owner.IsVisible) return;
        _gapCloseTimer?.Stop();
        // 锚点没有可预览的窗口：若当前有预览开着则立即关闭（悬停移到无预览图标上）
        if (_resolveItem(anchor)?.Group?.Windows.Count is not > 0)
        {
            if (_open) Close();
            return;
        }
        // 同一个 anchor 悬停时跳过重建（左侧闪烁的主要原因）
        if (ReferenceEquals(_anchor, anchor) && _open) return;
        Close();
        _pendingAnchor = anchor;
        _toolTipSuppressed = anchor;
        _toolTipWasEnabled = ToolTipService.GetIsEnabled(anchor);
        ToolTipService.SetIsEnabled(anchor, false);
        _hoverTimer.Start();
    }

    /// <summary>当前预览锚定的元素；没有打开的预览时为 null。</summary>
    internal UIElement? CurrentAnchor => _open ? _anchor : null;

    private DispatcherTimer? _gapCloseTimer;

    /// <summary>
    /// 指针在 dock 上离开了锚定图标：延迟关闭，给指针时间移入预览弹窗；
    /// 到期时若指针已在弹窗上（用户去选窗口）则保持显示。
    /// </summary>
    internal void AnchorPointerLeft()
    {
        if (!_open) return;
        _gapCloseTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _gapCloseTimer.Tick += (_, _) =>
        {
            _gapCloseTimer.Stop();
            if (_open && !IsPointerOverPopup()) Close();
        };
        _gapCloseTimer.Stop();
        _gapCloseTimer.Start();
    }

    /// <summary>指针当前是否位于预览弹窗或其中的窗口缩略卡上。</summary>
    private bool IsPointerOverPopup()
    {
        if (!DockNativeMethods.GetCursorPos(out var cursor)) return false;
        if (PresentationSource.FromVisual(_card) is HwndSource source && Contains(source.Handle, cursor)) return true;
        foreach (var card in _cards)
        {
            if (card.Host is { IsDisposed: false } host && Contains(host.NativeHandle, cursor)) return true;
        }
        return false;
    }

    internal void Refresh()
    {
        if (_open && !IsCurrentItem()) Close();
    }

    internal void Close()
    {
        Interlocked.Increment(ref _generation);
        _hoverTimer.Stop();
        _watchTimer.Stop();
        // 确保渲染回调不会在 Close 后继续改变 UI
        if (_showAfterStableHandler is not null)
        {
            CompositionTarget.Rendering -= _showAfterStableHandler;
            _showAfterStableHandler = null;
        }
        _renderingHookActive = false;
        _pendingAnchor = null;
        InputManager.Current.PreProcessInput -= OnPreProcessInput;
        if (_popupSource is not null)
        {
            _popupSource.RemoveHook(PreventActivation);
            _popupSource = null;
        }
        _open = false;
        _gapCloseTimer?.Stop();
        if (_popup.IsOpen) _popup.IsOpen = false;
        ReleaseVisuals();
        if (_toolTipSuppressed is not null)
        {
            ToolTipService.SetIsEnabled(_toolTipSuppressed, _toolTipWasEnabled);
            _toolTipSuppressed = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Close();
        _disposed = true;
        _hoverTimer.Stop();
        _watchTimer.Stop();
    }

    private UIElement BuildContent()
    {
        var header = new DockPanel { Margin = new Thickness(7, 2, 4, 6) };
        var title = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = _inkBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _headerTitle = title;
        System.Windows.Controls.DockPanel.SetDock(title, System.Windows.Controls.Dock.Left);
        header.Children.Add(title);
        var count = new TextBlock
        {
            FontSize = 11,
            Foreground = _inkBrush,
            Opacity = 0.72,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _headerCount = count;
        System.Windows.Controls.DockPanel.SetDock(count, System.Windows.Controls.Dock.Right);
        header.Children.Add(count);
        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(_scroller);
        return panel;
    }

    private void OpenPending()
    {
        _hoverTimer.Stop();
        var anchor = _pendingAnchor;
        _pendingAnchor = null;
        if (_disposed || anchor is null || !_owner.IsVisible || !anchor.IsVisible) return;
        var item = _resolveItem(anchor);
        if (item?.Group?.Windows.Count is not > 0) return;

        Interlocked.Increment(ref _generation);
        _anchor = anchor;
        _sourceHandles = item.Group.Windows.Select(window => window.Handle).ToArray();
        _cards.Clear();
        _cardsPanel.Children.Clear();
        _headerTitle.Text = item.DisplayName;
        _headerCount.Text = item.WindowCount > 1 ? $"{item.WindowCount} 个窗口" : string.Empty;
        ConfigureBounds(item.WindowCount);
        foreach (var window in item.Group.Windows)
        {
            _cardsPanel.Children.Add(BuildWindowCard(window));
        }
        for (var index = 0; index < _cards.Count; index++)
        {
            if (_cards[index].Root is Border root)
            {
                root.BorderThickness = new Thickness(0, 0, index == _cards.Count - 1 ? 0 : 1, 0);
            }
        }

        _lastPointerInside = DateTimeOffset.UtcNow;
        _tick = 0;
        _open = true;
        // 在 PlacementCallback 返回正确坐标前隐藏整个卡片，
        // 避免左侧 Dock 上预览窗口先在 (0,0) 位置显示一帧再跳到目标位置
        _card.Opacity = 0;
        _popup.PlacementTarget = anchor;
        InputManager.Current.PreProcessInput += OnPreProcessInput;
        _popup.IsOpen = true;
        _watchTimer.Start();
    }

    private void ConfigureBounds(int windowCount)
    {
        var scale = VisualTreeHelper.GetDpi(_owner);
        var work = _workArea();
        var dock = _dockBounds();
        if (!work.HasArea) work = dock;
        var availableWidth = work.HasArea ? work.Width / scale.DpiScaleX - 16d : 364d;
        // Win10-native style: each open window is its own tile in one horizontal row.
        _windowTileWidth = windowCount > 1
            ? Math.Clamp((availableWidth - 14d) / Math.Min(windowCount, 3d), 236d, 320d)
            : 380d;
        _card.Width = Math.Max(1d, windowCount > 1
            ? Math.Min(availableWidth, _windowTileWidth * Math.Min(windowCount, 3d) + 14d)
            : 380d);
        var availableHeight = _edge() switch
        {
            DockEdge.Bottom => dock.Top - work.Top,
            DockEdge.Top => work.Bottom - dock.Bottom,
            DockEdge.Left => dock.Right - work.Left,
            DockEdge.Right => work.Right - dock.Left,
            _ => work.Height
        };
        var maxHeight = availableHeight > 0 ? availableHeight / scale.DpiScaleY - 72d : 360d;
        _scroller.MaxHeight = Math.Max(1d, Math.Min(windowCount > 1 ? 330d : 380d, maxHeight));
    }

    private Border BuildWindowCard(TrackedWindow window)
    {
        var title = new TextBlock
        {
            Text = WindowTitle(window),
            Foreground = _inkBrush,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(7, 5, 7, 6)
        };
        // The area height follows the source aspect ratio so the fitted thumbnail
        // fills it edge to edge instead of leaving letterbox bands.
        var previewArea = new Grid
        {
            Height = 148,
            Margin = new Thickness(6, 0, 6, 4),
            Background = Brushes.Transparent,
            ClipToBounds = true
        };
        void FitAspect(int sourceWidth, int sourceHeight) => FitPreviewHeight(previewArea, sourceWidth, sourceHeight);
        var fallback = BuildFallbackContent(window);
        var snapshot = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        previewArea.Children.Add(fallback);
        previewArea.Children.Add(snapshot);
        var generation = _generation;
        DwmThumbnailHost? host = null;
        void Complete(bool succeeded)
        {
            if (_disposed || !_owner.IsVisible || !IsOwnerHandleAlive()) return;
            try
            {
                _owner.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    _ = OnDwmCompleted(generation, window, previewArea, fallback, snapshot, host, succeeded)));
            }
            catch (InvalidOperationException)
            {
                // The owner can close between the guard above and dispatcher queueing.
            }
        }

        var compositionEnabled = false;
        try
        {
            compositionEnabled = DwmNative.DwmIsCompositionEnabled(out var enabled) >= 0 && enabled;
        }
        catch (DllNotFoundException)
        {
            compositionEnabled = false;
        }
        if (compositionEnabled)
        {
            host = new DwmThumbnailHost(window.Handle, SurfaceColor(), FitAspect, () => _ = ActivateAsync(window), Complete);
            previewArea.Children.Add(host);
        }
        else
        {
            _ = ApplyStaticPreviewAsync(generation, window, previewArea, fallback, snapshot, null);
        }
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(4, 0, 2, 3)
        };
        buttons.Children.Add(CreateCommandButton("M 1,1 L 9,1 L 9,9 L 1,9 Z", "最大化", () => MaximizeAsync(window)));
        buttons.Children.Add(CreateCommandButton("M 1.5,1.5 L 8.5,8.5 M 8.5,1.5 L 1.5,8.5", "关闭", () => CloseWindow(window)));
        var root = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = _borderBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            CornerRadius = new CornerRadius(5),
            Width = Math.Max(120d, _windowTileWidth - 14d),
            Cursor = Cursors.Hand,
            Child = new StackPanel
            {
                Children = { title, previewArea, buttons }
            }
        };
        AutomationProperties.SetName(root, window.Title);
        root.MouseLeftButtonUp += async (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left || IsInsideButton(e.OriginalSource)) return;
            e.Handled = true;
            await ActivateAsync(window);
        };
        var card = new PreviewCard(root, title, previewArea, buttons, host, window, Complete);
        _cards.Add(card);
        return root;
    }

    private async Task OnDwmCompleted(
        long generation,
        TrackedWindow window,
        Panel previewArea,
        FrameworkElement fallback,
        Image snapshot,
        DwmThumbnailHost? host,
        bool succeeded)
    {
        if (!IsCurrentGeneration(generation)
            || host is null
            || host.IsDisposed
            || !previewArea.Children.Contains(host))
        {
            return;
        }

        if (!succeeded)
        {
            Services.StartupLog.Write($"DockPreview: DWM 缩略图不可用，改用静态截图 source=0x{window.Handle:X}");
            await ApplyStaticPreviewAsync(generation, window, previewArea, fallback, snapshot, host);
            return;
        }

        fallback.Visibility = Visibility.Collapsed;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var rendered = await PreviewScreenshotCapture.CaptureRenderedWindowAsync(host.NativeHandle);
            if (!IsCurrentGeneration(generation)
                || host.IsDisposed
                || !previewArea.Children.Contains(host))
            {
                return;
            }

            // A failed screen read is unknown, not proof that DWM is blank.
            if (rendered is null || !IsBlankPreview(rendered)) return;
            if (attempt == 0) await Task.Delay(100);
        }

        await ApplyStaticPreviewAsync(generation, window, previewArea, fallback, snapshot, host);
    }

    private async Task ApplyStaticPreviewAsync(
        long generation,
        TrackedWindow window,
        Panel previewArea,
        FrameworkElement fallback,
        Image snapshot,
        DwmThumbnailHost? host)
    {
        if (!IsCurrentGeneration(generation)) return;
        if (host is not null)
        {
            previewArea.Children.Remove(host);
            host.Dispose();
        }

        fallback.Visibility = Visibility.Visible;
        snapshot.Visibility = Visibility.Collapsed;
        var screenshot = await PreviewScreenshotCapture.CaptureWindowAsync(window.Handle);
        if (!IsCurrentGeneration(generation) || screenshot is null || IsBlankPreview(screenshot)) return;

        FitPreviewHeight(previewArea, screenshot.PixelWidth, screenshot.PixelHeight);
        snapshot.Source = screenshot;
        snapshot.Visibility = Visibility.Visible;
        fallback.Visibility = Visibility.Collapsed;
    }

    private bool IsCurrentGeneration(long generation) =>
        !_disposed && _owner.IsVisible && IsOwnerHandleAlive() && _open && generation == _generation;

    private bool IsOwnerHandleAlive()
    {
        try
        {
            return new WindowInteropHelper(_owner).Handle != 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private FrameworkElement BuildFallbackContent(TrackedWindow window)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10)
        };
        if (DockAppResolver.FromWindow(window.Handle) is { } icon)
        {
            content.Children.Add(new Image
            {
                Source = icon,
                Width = 56,
                Height = 56,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        var labels = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 230
        };
        var minimized = DockNativeMethods.IsIconic(window.Handle);
        labels.Children.Add(new TextBlock
        {
            Text = minimized ? "窗口已最小化" : "窗口画面暂不可用",
            Foreground = _inkBrush,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        labels.Children.Add(new TextBlock
        {
            Text = minimized
                ? "暂时无法显示画面；单击此处恢复窗口"
                : "窗口仍在运行；单击此处恢复或切换",
            Foreground = _inkBrush,
            FontSize = 11,
            Opacity = 0.65,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(labels);
        return content;
    }

    private Button CreateCommandButton(string iconData, string name, Action action)
    {
        // Vector icons render identically on Windows 10, which ships neither the
        // Segoe Fluent Icons family nor every newer glyph code point.
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(iconData),
            Stroke = _inkBrush,
            StrokeThickness = 1.1,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeMiterLimit = 1,
            Width = 9,
            Height = 9,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var button = new Button
        {
            Content = icon,
            Width = 28,
            Height = 26,
            Margin = new Thickness(2),
            ToolTip = name,
            Focusable = false,
            Style = _buttonStyle
        };
        AutomationProperties.SetName(button, name);
        button.Click += (_, e) =>
        {
            e.Handled = true;
            action();
        };
        return button;
    }

    private static void FitPreviewHeight(FrameworkElement area, int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return;
        var width = area.ActualWidth > 0 ? area.ActualWidth : 354d;
        area.Height = Math.Clamp(width * sourceHeight / sourceWidth, 96d, 248d);
    }

    private Color SurfaceColor() =>
        _surfaceBrush is SolidColorBrush solid && solid.Color.A > 0
            ? solid.Color
            : SystemColors.WindowColor;

    private async Task ActivateAsync(TrackedWindow window)
    {
        Close();
        if (!DockNativeMethods.IsWindow(window.Handle)) return;
        var result = await WindowCommandService.FocusAsync(
            window,
            DockNativeMethods.IsIconic(window.Handle),
            WindowTitle(window));
        _report?.Invoke(result);
    }

    private async void MaximizeAsync(TrackedWindow window)
    {
        Close();
        if (!DockNativeMethods.IsWindow(window.Handle)) return;
        DockNativeMethods.ShowWindowAsync(window.Handle, SwMaximize);
        var result = await WindowCommandService.FocusAsync(window, false, WindowTitle(window));
        _report?.Invoke(result);
    }

    private void CloseWindow(TrackedWindow window)
    {
        Close();
        if (DockNativeMethods.IsWindow(window.Handle))
        {
            DockNativeMethods.PostMessageW(window.Handle, WmClose, 0, 0);
        }
    }

    private void Watch()
    {
        if (!_open) return;
        if (!_owner.IsVisible || !IsCurrentItem())
        {
            Close();
            return;
        }
        if (IsPointerInside())
        {
            _lastPointerInside = DateTimeOffset.UtcNow;
        }
        else if (DateTimeOffset.UtcNow - _lastPointerInside >= LeaveDelay)
        {
            Close();
            return;
        }

        if ((++_tick % 8) != 0) return;
        foreach (var card in _cards)
        {
            if (!DockNativeMethods.IsWindow(card.Window.Handle)) card.MarkClosed();
        }
        if (_cards.All(card => card.IsClosed)) Close();
    }

    private void UpdateThumbnailVisibility()
    {
        if (!_open || !_scroller.IsVisible || _scroller.ViewportHeight <= 0) return;
        var viewport = new Rect(0, 0, _scroller.ViewportWidth, _scroller.ViewportHeight);
        foreach (var card in _cards)
        {
            if (card.Host is not { IsDisposed: false } host) continue;
            var bounds = card.Root.TransformToAncestor(_scroller).TransformBounds(new Rect(card.Root.RenderSize));
            host.SetVisible(viewport.Contains(bounds));
        }
    }

    private bool IsCurrentItem()
    {
        if (_anchor is null || !_anchor.IsVisible) return false;
        var item = _resolveItem(_anchor);
        if (item?.Group is null) return false;
        return item.Group.Windows.Select(window => window.Handle).SequenceEqual(_sourceHandles);
    }

    private bool IsPointerInside()
    {
        if (!DockNativeMethods.GetCursorPos(out var cursor)) return true;
        if (Contains(new WindowInteropHelper(_owner).Handle, cursor)) return true;
        if (PresentationSource.FromVisual(_card) is HwndSource source
            && Contains(source.Handle, cursor))
        {
            return true;
        }
        foreach (var card in _cards)
        {
            if (card.Host is { IsDisposed: false } host && Contains(host.NativeHandle, cursor)) return true;
        }
        var popupRect = ReadRect(PresentationSource.FromVisual(_card) is HwndSource popupSource
            ? popupSource.Handle
            : 0);
        var dockRect = ReadRect(new WindowInteropHelper(_owner).Handle);
        return popupRect.HasValue && dockRect.HasValue && ContainsBridge(dockRect.Value, popupRect.Value, cursor);
    }

    private bool Contains(nint handle, DockNativeMethods.NativePoint point)
    {
        var rect = ReadRect(handle);
        return rect is { } value && point.X >= value.Left && point.X < value.Right
            && point.Y >= value.Top && point.Y < value.Bottom;
    }

    private static DockNativeMethods.NativeRect? ReadRect(nint handle)
    {
        if (handle != 0 && DockNativeMethods.GetWindowRect(handle, out var rect)) return rect;
        return null;
    }

    private static bool ContainsBridge(
        DockNativeMethods.NativeRect dock,
        DockNativeMethods.NativeRect popup,
        DockNativeMethods.NativePoint point)
    {
        var left = Math.Max(dock.Left, popup.Left);
        var right = Math.Min(dock.Right, popup.Right);
        var top = Math.Max(dock.Top, popup.Top);
        var bottom = Math.Min(dock.Bottom, popup.Bottom);
        var horizontalOverlap = right - left >= Math.Min(24, Math.Min(dock.Right - dock.Left, popup.Right - popup.Left));
        var verticalOverlap = bottom - top >= Math.Min(24, Math.Min(dock.Bottom - dock.Top, popup.Bottom - popup.Top));
        var horizontalGap = verticalOverlap
            && point.Y >= top && point.Y < bottom
            && ((point.X >= popup.Right && point.X <= dock.Right + 24)
                || (point.X >= dock.Left - 24 && point.X <= popup.Left));
        var verticalGap = horizontalOverlap
            && point.X >= left && point.X < right
            && ((point.Y >= popup.Bottom && point.Y <= dock.Bottom + 24)
                || (point.Y >= dock.Top - 24 && point.Y <= popup.Top));
        return horizontalGap || verticalGap;
    }

    private System.Windows.Point CalculatePlacement(Size popupSize)
    {
        var scale = VisualTreeHelper.GetDpi(_owner);
        var work = _workArea();
        var dock = _dockBounds();
        if (!work.HasArea) work = dock;
        var width = Math.Max(1, (int)Math.Round(popupSize.Width * scale.DpiScaleX));
        var height = Math.Max(1, (int)Math.Round(popupSize.Height * scale.DpiScaleY));
        var anchor = _anchor is null ? default : _anchor.PointToScreen(new Point(_anchor.RenderSize.Width / 2d, _anchor.RenderSize.Height / 2d));
        var centerX = _anchor is null ? (dock.Left + dock.Right) / 2 : (int)Math.Round(anchor.X);
        var centerY = _anchor is null ? (dock.Top + dock.Bottom) / 2 : (int)Math.Round(anchor.Y);
        var gap = (int)Math.Round(8d * scale.DpiScaleX);
        var x = centerX - width / 2;
        var y = centerY - height / 2;
        switch (_edge())
        {
            case DockEdge.Bottom:
                y = dock.Top - gap - height;
                break;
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
        var origin = _anchor?.PointToScreen(default) ?? _owner.PointToScreen(default);
        return new System.Windows.Point(
            (x - origin.X) / scale.DpiScaleX,
            (y - origin.Y) / scale.DpiScaleY);
    }

    private void OnPopupOpened(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(_card) is not HwndSource source) return;
        _popupSource = source;
        source.AddHook(PreventActivation);
        var style = NativeMethods.GetWindowLongPtr(source.Handle, GwlExStyle);
        NativeMethods.SetWindowLongPtr(source.Handle, GwlExStyle, (nint)((long)style | WsExNoActivate | WsExToolWindow));
        // 延迟 2 帧再显示：让 PlacementCallback 的坐标完全生效，
        // 同时 DwmThumbnailHost.SyncBounds 能读到正确位置。
        _renderingFrames = 0;
        _renderingHookActive = true;
        _showAfterStableHandler = ShowAfterStable;
        CompositionTarget.Rendering += _showAfterStableHandler;
    }

    private void ShowAfterStable(object? sender, EventArgs args)
    {
        if (!_renderingHookActive) return;
        _renderingFrames++;
        if (_renderingFrames < 2) return;
        CompositionTarget.Rendering -= _showAfterStableHandler;
        _showAfterStableHandler = null;
        _renderingHookActive = false;
        if (!_open || !_card.IsVisible) return;
        // Placement 稳定后，解除所有 DwmThumbnailHost 的显示抑制
        // 让 SyncBounds 真正 ShowWindow 原生 DWM 窗口
        foreach (var card in _cards)
        {
            if (card.Host is { } host)
            {
                host.UnsuppressAndShow();
            }
        }
        UpdateThumbnailVisibility();
        _card.Opacity = 1;
    }

    private void OnPopupClosed(object? sender, EventArgs e)
    {
        if (_popup.IsOpen) return;
        Interlocked.Increment(ref _generation);
        _open = false;
        _watchTimer.Stop();
        ReleaseVisuals();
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

    private void OnPreProcessInput(object sender, PreProcessInputEventArgs e)
    {
        if (_open && e.StagingItem.Input is KeyEventArgs { Key: Key.Escape, IsDown: true })
        {
            Close();
        }
    }

    private void ReleaseVisuals()
    {
        InputManager.Current.PreProcessInput -= OnPreProcessInput;
        if (_popupSource is not null)
        {
            _popupSource.RemoveHook(PreventActivation);
            _popupSource = null;
        }
        foreach (var card in _cards)
        {
            card.Host?.Dispose();
        }
        _cards.Clear();
        _cardsPanel.Children.Clear();
        _sourceHandles = [];
        _anchor = null;
    }

    private static bool IsInsideButton(object source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is Button) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private static Brush ResourceBrush(FrameworkElement owner, string key, Brush fallback) =>
        owner.TryFindResource(key) as Brush ?? fallback;

    private static string WindowTitle(TrackedWindow window) =>
        string.IsNullOrWhiteSpace(window.Title) ? "无标题窗口" : window.Title;

    private sealed class PreviewCard(
        FrameworkElement root,
        TextBlock title,
        Panel previewArea,
        FrameworkElement buttons,
        DwmThumbnailHost? host,
        TrackedWindow window,
        Action<bool> completePreview)
    {
        internal FrameworkElement Root { get; } = root;
        internal TextBlock Title { get; } = title;
        internal Panel PreviewArea { get; } = previewArea;
        internal DwmThumbnailHost? Host { get; private set; } = host;
        internal TrackedWindow Window { get; } = window;
        internal Action<bool> CompletePreview { get; } = completePreview;
        internal bool IsClosed { get; private set; }

        internal void MarkClosed()
        {
            if (IsClosed) return;
            IsClosed = true;
            Title.Text = "窗口已关闭";
            AutomationProperties.SetName(Root, Title.Text);
            Root.Cursor = Cursors.Arrow;
            buttons.IsEnabled = false;
            PreviewArea.Children.Clear();
            PreviewArea.Height = 64;
            PreviewArea.Children.Add(new TextBlock
            {
                Text = "窗口已关闭",
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            Host?.Dispose();
            Host = null;
        }
    }

    internal static bool IsBlankPreview(BitmapSource source)
    {
        if (source.PixelWidth <= 0 || source.PixelHeight <= 0) return true;
        var converted = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        converted.Freeze();
        var stride = checked(converted.PixelWidth * 4);
        var pixels = new byte[checked(stride * converted.PixelHeight)];
        converted.CopyPixels(pixels, stride, 0);
        var allTransparent = true;
        var allBlack = true;
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            if (pixels[offset + 3] != 0) allTransparent = false;
            if (pixels[offset] > 8 || pixels[offset + 1] > 8 || pixels[offset + 2] > 8) allBlack = false;
            if (!allTransparent && !allBlack) return false;
        }
        return allTransparent || allBlack;
    }

    private static class PreviewScreenshotCapture
    {
        private const int SrcCopy = 0x00CC0020;
        private const int CaptureBlt = 0x40000000;
        private const int Blackness = 0x00000042;
        private const uint PrintRenderFullContent = 2;
        private const int MaxDimension = 4096;
        private const int MaxPixels = 16_777_216;

        internal static Task<BitmapSource?> CaptureWindowAsync(nint window) =>
            CaptureAsync(window, printWindow: true);

        internal static Task<BitmapSource?> CaptureRenderedWindowAsync(nint window) =>
            CaptureAsync(window, printWindow: false);

        private static Task<BitmapSource?> CaptureAsync(nint window, bool printWindow)
        {
            var completion = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                BitmapSource? result = null;
                try
                {
                    if (printWindow) result = CapturePrintedWindow(window);
                    else result = CaptureRenderedWindow(window);
                }
                catch
                {
                    result = null;
                }
                completion.TrySetResult(result);
            })
            {
                IsBackground = true,
                Name = printWindow ? "BingLan.DockPreviewScreenshot" : "BingLan.DockDwmValidation"
            };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            return completion.Task;
        }

        private static BitmapSource? CapturePrintedWindow(nint window)
        {
            if (!TryGetSize(window, out var width, out var height)) return null;
            var bitmap = CaptureBitmap(window, width, height, printWindow: true);
            return bitmap is null || IsBlankPreview(bitmap) ? null : bitmap;
        }

        private static BitmapSource? CaptureRenderedWindow(nint window)
        {
            if (!TryGetSize(window, out var width, out var height)) return null;
            return CaptureBitmap(window, width, height, printWindow: false);
        }

        private static bool TryGetSize(nint window, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (window == 0 || !DockNativeMethods.GetWindowRect(window, out var rect)) return false;
            width = rect.Right - rect.Left;
            height = rect.Bottom - rect.Top;
            return width is > 0 and <= MaxDimension
                && height is > 0 and <= MaxDimension
                && (long)width * height <= MaxPixels;
        }

        private static BitmapSource? CaptureBitmap(nint window, int width, int height, bool printWindow)
        {
            var screenDc = GetDC(0);
            if (screenDc == 0) return null;
            nint memoryDc = 0;
            nint bitmap = 0;
            nint previous = 0;
            try
            {
                memoryDc = CreateCompatibleDC(screenDc);
                bitmap = CreateCompatibleBitmap(screenDc, width, height);
                if (memoryDc == 0 || bitmap == 0) return null;
                previous = SelectObject(memoryDc, bitmap);
                if (previous == 0) return null;

                if (printWindow)
                {
                    PatBlt(memoryDc, 0, 0, width, height, Blackness);
                    if (!PrintWindow(window, memoryDc, PrintRenderFullContent)) return null;
                    GdiFlush();
                }
                else if (!DockNativeMethods.GetWindowRect(window, out var rect)
                    || !BitBlt(memoryDc, 0, 0, width, height, screenDc, rect.Left, rect.Top, SrcCopy | CaptureBlt))
                {
                    return null;
                }

                var source = Imaging.CreateBitmapSourceFromHBitmap(
                    bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                if (previous != 0 && memoryDc != 0) SelectObject(memoryDc, previous);
                if (bitmap != 0) DeleteObject(bitmap);
                if (memoryDc != 0) DeleteDC(memoryDc);
                ReleaseDC(0, screenDc);
            }
        }

        [DllImport("user32.dll")]
        private static extern nint GetDC(nint window);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(nint window, nint deviceContext);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PrintWindow(nint window, nint deviceContext, uint flags);

        [DllImport("gdi32.dll")]
        private static extern nint CreateCompatibleDC(nint deviceContext);

        [DllImport("gdi32.dll")]
        private static extern nint CreateCompatibleBitmap(nint deviceContext, int width, int height);

        [DllImport("gdi32.dll")]
        private static extern nint SelectObject(nint deviceContext, nint value);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PatBlt(nint deviceContext, int x, int y, int width, int height, int operation);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BitBlt(
            nint destination,
            int destinationX,
            int destinationY,
            int width,
            int height,
            nint source,
            int sourceX,
            int sourceY,
            int operation);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GdiFlush();

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteDC(nint deviceContext);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(nint value);
    }

    private sealed class DwmThumbnailHost : FrameworkElement
    {
        private const string ThumbnailClassName = "BingLanDockThumbnail";
        private const int GwlUserData = -21;
        private const int IdcHand = 32649;
        private const uint WmMouseWheel = 0x020A;
        private const uint WmEraseBackground = 0x0014;
        private const uint WsPopup = 0x80000000;

        // RegisterClassEx keeps the procedure pointer for the process lifetime, so the
        // delegate must stay reachable through a static field rather than an instance.
        private static readonly NativeMethods.WindowProcedure SharedProcedure = StaticWindowProcedure;
        private static bool _classRegistered;

        private readonly nint _sourceWindow;
        private readonly Action<int, int> _sourceSizeResolved;
        private readonly Action _activate;
        private readonly Action<bool> _completed;
        private readonly DispatcherTimer _retryTimer;
        private readonly nint _backdropBrush;
        private GCHandle _selfHandle;
        private nint _ownerWindow;
        private nint _window;
        private nint _thumbnail;
        private DockNativeMethods.NativeRect _lastBounds;
        private bool _hasBounds;
        private bool _shown;
        private bool _showSuppressed = true; // 在 Popup Placement 稳定前不 ShowWindow
        private bool _sourceSizeReported;
        private bool _visible = true;
        private int _retryCount;
        private bool _disposed;
        private bool _completionReported;

        internal DwmThumbnailHost(
            nint sourceWindow,
            Color backdrop,
            Action<int, int> sourceSizeResolved,
            Action activate,
            Action<bool> completed)
        {
            _sourceWindow = sourceWindow;
            _sourceSizeResolved = sourceSizeResolved;
            _activate = activate;
            _completed = completed;
            _backdropBrush = DwmNative.CreateSolidBrush(
                backdrop.R | (backdrop.G << 8) | (backdrop.B << 16));
            _retryTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _retryTimer.Tick += (_, _) =>
            {
                if (_disposed || _completionReported) return;
                Attempt();
                if (_completionReported || ++_retryCount < 6) return;
                _retryTimer.Stop();
                Complete(false);
            };
            Focusable = false;
            Loaded += OnElementLoaded;
            Unloaded += OnElementUnloaded;
        }

        private void OnElementLoaded(object sender, RoutedEventArgs e)
        {
            LayoutUpdated += OnLayoutUpdated;
            Attempt();
        }

        private void OnElementUnloaded(object sender, RoutedEventArgs e)
        {
            LayoutUpdated -= OnLayoutUpdated;
        }

        internal nint NativeHandle => _disposed ? 0 : _window;
        internal bool IsDisposed => _disposed;

        internal void SetVisible(bool visible)
        {
            if (_disposed) return;
            if (_visible == visible)
            {
                if (visible) SyncBounds(force: true);
                return;
            }
            _visible = visible;
            if (_window == 0) return;
            if (visible) SyncBounds(force: true);
            else if (_shown)
            {
                _shown = false;
                NativeMethods.ShowWindow(_window, 0);
            }
        }

        /// <summary>
        /// 解除 Placement 抑制并强制 SyncBounds ShowWindow。
        /// DockWindowPreview.ShowAfterStable 在 Popup 位置稳定后调用。
        /// </summary>
        internal void UnsuppressAndShow()
        {
            if (_disposed) return;
            _showSuppressed = false;
            SyncBounds(force: true);
        }

        private void OnLayoutUpdated(object? sender, EventArgs e) => SyncBounds(force: false);

        private void Attempt()
        {
            if (_disposed || _completionReported) return;
            if (!EnsureWindow())
            {
                if (!_retryTimer.IsEnabled) _retryTimer.Start();
                return;
            }
            SyncBounds(force: false);
            if (!TryCreateThumbnail() && !_retryTimer.IsEnabled) _retryTimer.Start();
        }

        private static bool EnsureClass()
        {
            if (_classRegistered) return true;
            var windowClass = new NativeMethods.WindowClass
            {
                Size = (uint)Marshal.SizeOf<NativeMethods.WindowClass>(),
                Procedure = SharedProcedure,
                WindowExtra = nint.Size,
                Background = 0,
                Cursor = DwmNative.LoadCursorW(0, IdcHand),
                Name = ThumbnailClassName
            };
            _classRegistered = NativeMethods.RegisterClassEx(ref windowClass) != 0;
            return _classRegistered;
        }

        private bool EnsureWindow()
        {
            if (_disposed) return false;
            if (_window != 0) return true;
            _ownerWindow = (PresentationSource.FromVisual(this) as HwndSource)?.Handle ?? 0;
            if (_ownerWindow == 0 || !EnsureClass()) return false;
            _selfHandle = GCHandle.Alloc(this);
            // 创建窗口时用 SW_HIDE 立即隐藏，防止在 (0,0) 屏幕左上角显示一帧
            // 真正显示由 SyncBounds 在 bounds 与 owner 窗口确认重叠后通过 SWP_SHOWWINDOW 控制
            _window = NativeMethods.CreateWindowEx(
                (uint)(NativeMethods.WsExToolWindow | NativeMethods.WsExNoActivate),
                ThumbnailClassName,
                "冰蓝 Dock 预览",
                WsPopup,
                0, 0, 1, 1,
                _ownerWindow, 0, 0, 0);
            if (_window == 0)
            {
                _selfHandle.Free();
                Complete(false);
                return false;
            }
            NativeMethods.SetWindowLongPtr(_window, GwlUserData, GCHandle.ToIntPtr(_selfHandle));
            // 立即隐藏：防止 CreateWindowEx 在 (0,0) 生成的 1x1 窗口被短暂显示
            NativeMethods.ShowWindow(_window, 0); // SW_HIDE
            _shown = false;
            return true;
        }

        private bool TryCreateThumbnail()
        {
            if (_disposed || _completionReported || _window == 0) return false;
            if (_thumbnail == 0)
            {
                int result;
                try
                {
                    result = DwmNative.DwmRegisterThumbnail(_window, _sourceWindow, out _thumbnail);
                }
                catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
                {
                    if (_retryCount == 0)
                    {
                        Services.StartupLog.Write($"DockPreview: DWM 接口不可用：{ex.Message}");
                    }
                    return false;
                }
                if (result < 0)
                {
                    // Logging the failure is the only signal a caller can act on when a
                    // window cannot be thumbnailed (elevated/UWP/cloaked sources).
                    if (_retryCount == 0)
                    {
                        Services.StartupLog.Write($"DockPreview: DwmRegisterThumbnail 失败 0x{result:X8} source=0x{_sourceWindow:X}");
                    }
                    _thumbnail = 0;
                    return false;
                }
            }
            if (!UpdateThumbnail())
            {
                ReleaseThumbnail();
                return false;
            }
            // Apply the aspect-derived height before the first show so the window never
            // appears at the provisional size and then jumps.
            if (IsVisible) UpdateLayout();
            SyncBounds(force: true);
            // Layout may not have produced a size yet; SyncBounds reports success once the
            // window is actually on screen, so the blank-frame check never reads a 1x1 window.
            if (_shown) Complete(true);
            return true;
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            SyncBounds(force: true);
        }

        private void SyncBounds(bool force)
        {
            if (_disposed || _window == 0) return;
            if (_thumbnail == 0 || !_visible || !IsVisible
                || PresentationSource.FromVisual(this) is not HwndSource
                || RenderSize.Width < 1 || RenderSize.Height < 1)
            {
                if (_shown)
                {
                    _shown = false;
                    NativeMethods.ShowWindow(_window, 0);
                }
                return;
            }
            var scale = VisualTreeHelper.GetDpi(this);
            var origin = PointToScreen(new Point(0, 0));
            var x = (int)Math.Round(origin.X);
            var y = (int)Math.Round(origin.Y);
            var width = Math.Max(1, (int)Math.Round(RenderSize.Width * scale.DpiScaleX));
            var height = Math.Max(1, (int)Math.Round(RenderSize.Height * scale.DpiScaleY));
            var bounds = new DockNativeMethods.NativeRect
            {
                Left = x,
                Top = y,
                Right = x + width,
                Bottom = y + height
            };
            // PointToScreen lags the popup placement by a frame: early passes still use
            // the pre-placement screen origin, which briefly flashed a host at the
            // desktop's left edge. Only show once the bounds really overlap the popup.
            if (!DockNativeMethods.GetWindowRect(_ownerWindow, out var ownerRect)
                || bounds.Right <= ownerRect.Left + 8 || bounds.Left >= ownerRect.Right - 8
                || bounds.Bottom <= ownerRect.Top + 8 || bounds.Top >= ownerRect.Bottom - 8)
            {
                if (_shown)
                {
                    _shown = false;
                    NativeMethods.ShowWindow(_window, 0);
                }
                return;
            }
            if (!force && _hasBounds && _shown
                && _lastBounds.Left == bounds.Left && _lastBounds.Top == bounds.Top
                && _lastBounds.Right == bounds.Right && _lastBounds.Bottom == bounds.Bottom)
            {
                return;
            }
            _lastBounds = bounds;
            _hasBounds = true;
            var showing = !_shown;
            // Placement 稳定前不 ShowWindow——等 ShowAfterStable 解除抑制
            if (showing && _showSuppressed) return;
            _shown = true;
            NativeMethods.SetWindowPos(
                _window,
                showing ? DockNativeMethods.HwndTopmost : 0,
                x, y, width, height,
                showing
                    ? NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow
                    : NativeMethods.SwpNoActivate | NativeMethods.SwpNoZOrder);
            UpdateThumbnail();
            if (_thumbnail != 0) Complete(true);
        }

        private static nint StaticWindowProcedure(nint hwnd, uint message, nint wParam, nint lParam)
        {
            var data = NativeMethods.GetWindowLongPtr(hwnd, GwlUserData);
            if (data != 0 && GCHandle.FromIntPtr(data).Target is DwmThumbnailHost host)
            {
                return host.WindowProcedure(hwnd, message, wParam, lParam);
            }
            return NativeMethods.DefWindowProc(hwnd, message, wParam, lParam);
        }

        private nint WindowProcedure(nint hwnd, uint message, nint wParam, nint lParam)
        {
            switch (message)
            {
                case WmMouseActivate:
                    return MaNoActivate;
                case WmEraseBackground:
                {
                    if (_backdropBrush == 0) return NativeMethods.DefWindowProc(hwnd, message, wParam, lParam);
                    var dc = DwmNative.GetDC(hwnd);
                    if (dc == 0) return NativeMethods.DefWindowProc(hwnd, message, wParam, lParam);
                    if (DwmNative.GetClientRect(hwnd, out var client))
                    {
                        DwmNative.FillRect(dc, ref client, _backdropBrush);
                    }
                    DwmNative.ReleaseDC(hwnd, dc);
                    return 1;
                }
                case WmLeftButtonUp:
                    Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                    {
                        if (!_disposed) _activate();
                    }));
                    return 0;
                case WmMouseWheel:
                    if (_ownerWindow != 0)
                    {
                        DockNativeMethods.PostMessageW(_ownerWindow, WmMouseWheel, wParam, lParam);
                    }
                    return 0;
                default:
                    return NativeMethods.DefWindowProc(hwnd, message, wParam, lParam);
            }
        }

        private bool UpdateThumbnail()
        {
            if (_disposed || _thumbnail == 0) return false;
            var scale = VisualTreeHelper.GetDpi(this);
            var width = Math.Max(1, (int)Math.Round(RenderSize.Width * scale.DpiScaleX));
            var height = Math.Max(1, (int)Math.Round(RenderSize.Height * scale.DpiScaleY));
            var destination = new DwmNative.Rect(0, 0, width, height);
            bool success;
            try
            {
                success = DwmNative.DwmQueryThumbnailSourceSize(_thumbnail, out var sourceSize) >= 0;
                if (success && sourceSize.Width > 0 && sourceSize.Height > 0)
                {
                    if (!_sourceSizeReported)
                    {
                        _sourceSizeReported = true;
                        _sourceSizeResolved(sourceSize.Width, sourceSize.Height);
                    }
                    var ratio = Math.Min((double)width / sourceSize.Width, (double)height / sourceSize.Height);
                    var fittedWidth = Math.Max(1, (int)Math.Round(sourceSize.Width * ratio));
                    var fittedHeight = Math.Max(1, (int)Math.Round(sourceSize.Height * ratio));
                    destination = new DwmNative.Rect(
                        (width - fittedWidth) / 2,
                        (height - fittedHeight) / 2,
                        (width + fittedWidth) / 2,
                        (height + fittedHeight) / 2);
                }
                var properties = new DwmNative.ThumbnailProperties
                {
                    Flags = 0x00000001 | 0x00000004 | 0x00000008 | 0x00000010,
                    Destination = destination,
                    Opacity = 255,
                    Visible = true,
                    SourceClientAreaOnly = false
                };
                success &= DwmNative.DwmUpdateThumbnail(_thumbnail, ref properties) >= 0;
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
            {
                if (_retryCount == 0)
                {
                    Services.StartupLog.Write($"DockPreview: DWM 接口不可用：{ex.Message}");
                }
                return false;
            }
            return success;
        }

        private void Complete(bool succeeded)
        {
            if (_disposed || _completionReported) return;
            _completionReported = true;
            _retryTimer.Stop();
            _completed(succeeded);
        }

        private void ReleaseThumbnail()
        {
            if (_thumbnail != 0)
            {
                DwmNative.DwmUnregisterThumbnail(_thumbnail);
                _thumbnail = 0;
            }
        }

        internal void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _completionReported = true;
            _retryTimer.Stop();
            LayoutUpdated -= OnLayoutUpdated;
            Loaded -= OnElementLoaded;
            Unloaded -= OnElementUnloaded;
            ReleaseThumbnail();
            if (_window != 0)
            {
                NativeMethods.SetWindowLongPtr(_window, GwlUserData, 0);
                NativeMethods.DestroyWindow(_window);
                _window = 0;
            }
            if (_selfHandle.IsAllocated) _selfHandle.Free();
            if (_backdropBrush != 0) DwmNative.DeleteObject(_backdropBrush);
            _shown = false;
        }
    }

    private static class DwmNative
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect(int left, int top, int right, int bottom)
        {
            internal int Left = left;
            internal int Top = top;
            internal int Right = right;
            internal int Bottom = bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Size
        {
            internal int Width;
            internal int Height;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ThumbnailProperties
        {
            internal uint Flags;
            internal Rect Destination;
            internal Rect Source;
            internal byte Opacity;
            [MarshalAs(UnmanagedType.Bool)] internal bool Visible;
            [MarshalAs(UnmanagedType.Bool)] internal bool SourceClientAreaOnly;
        }

        [DllImport("dwmapi.dll")]
        internal static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);

        [DllImport("dwmapi.dll")]
        internal static extern int DwmUnregisterThumbnail(nint thumbnail);

        [DllImport("dwmapi.dll")]
        internal static extern int DwmQueryThumbnailSourceSize(nint thumbnail, out Size size);

        [DllImport("dwmapi.dll", EntryPoint = "DwmUpdateThumbnailProperties")]
        internal static extern int DwmUpdateThumbnail(nint thumbnail, ref ThumbnailProperties properties);

        [DllImport("dwmapi.dll")]
        internal static extern int DwmIsCompositionEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern nint LoadCursorW(nint instance, int cursorName);

        [DllImport("gdi32.dll")]
        internal static extern nint CreateSolidBrush(int colorRef);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeleteObject(nint value);

        [DllImport("user32.dll")]
        internal static extern nint GetDC(nint window);

        [DllImport("user32.dll")]
        internal static extern int ReleaseDC(nint window, nint deviceContext);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetClientRect(nint window, out DockNativeMethods.NativeRect rect);

        [DllImport("user32.dll", EntryPoint = "FillRect")]
        internal static extern int FillRect(nint deviceContext, ref DockNativeMethods.NativeRect rect, nint brush);
    }
}

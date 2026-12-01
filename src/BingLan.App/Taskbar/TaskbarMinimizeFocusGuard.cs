using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Threading;
using BingLan.App.Dock;
using BingLan.App.Interop;
using BingLan.App.Services;
using BingLan.Core.Dock;
using BingLan.Core.Taskbar;

namespace BingLan.App.Taskbar;

/// <summary>
/// Recovers an auto-hidden native taskbar after minimizing the last visible normal window.
/// Windows 11 passively falls foreground to <c>Shell_TrayWnd</c>; Windows 10 can re-show the
/// Win32 taskbar without moving foreground to it. Only acts within a narrow post-minimize
/// window when the pointer is away from the taskbar, no modifier or mouse button is held,
/// no system panel is open, and no app is flashing for attention.
/// </summary>
internal sealed class TaskbarMinimizeFocusGuard : IDisposable
{
    private const int ObjidWindow = 0;
    private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(60);

    private readonly Dispatcher _dispatcher;
    private readonly Func<bool> _hasAttentionFlash;
    private readonly Func<bool> _isSmartHideActive;
    private readonly Func<bool> _isFullHideActive;
    private readonly BackgroundWinEventPump _pump;
    private readonly bool _usesWin32Taskbar;
    private readonly List<BackgroundWinEventPump.WinEventSubscription> _subscriptions = [];
    private readonly Dictionary<nint, uint> _collapsedTaskbarsAtMinimize = [];
    private readonly DispatcherTimer _settleTimer;
    private nint _minimizingWindow;
    private nint _autoHideRestoreWindow;
    private long _lastMinimizeTick;
    private uint? _inputTickAtMinimize;
    private int _desktopFocusPending;
    private int _disposed;
    private volatile bool _suspended;
    private bool _win32RetractionStarted;

    internal void SetSuspended(bool suspended)
    {
        _suspended = suspended;
        if (suspended) CancelPendingMinimize();
    }

    internal TaskbarMinimizeFocusGuard(
        Dispatcher dispatcher,
        Func<bool> hasAttentionFlash,
        Func<bool> isSmartHideActive,
        Func<bool>? isFullHideActive = null,
        BackgroundWinEventPump? pump = null)
    {
        _dispatcher = dispatcher;
        _hasAttentionFlash = hasAttentionFlash;
        _isSmartHideActive = isSmartHideActive;
        _isFullHideActive = isFullHideActive ?? (() => false);
        _pump = pump ?? BackgroundWinEventPump.Shared;
        _usesWin32Taskbar = TaskbarCompatibility.UsesWin32Taskbar(Environment.OSVersion.Version.Build);
        _settleTimer = new DispatcherTimer(
            SettleDelay,
            DispatcherPriority.Input,
            (_, _) =>
            {
                _settleTimer!.Stop();
                RestorePendingAutoHide();
                if (Volatile.Read(ref _disposed) == 0)
                {
                    TryRecoverPassiveTaskbarFocus();
                }
            },
            dispatcher);
        _settleTimer.Stop();
    }

    internal void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || _subscriptions.Count > 0)
        {
            return;
        }

        // Minimizing our own windows (settings) hands focus to the taskbar too,
        // so this hook keeps events from the current process.
        Subscribe(
            DockNativeMethods.EventSystemMinimizeStart,
            DockNativeMethods.EventSystemMinimizeEnd,
            DockNativeMethods.WineventOutOfContext);
        Subscribe(
            DockNativeMethods.EventSystemForeground,
            DockNativeMethods.EventSystemForeground,
            BackgroundWinEventPump.DefaultFlags);
        if (_usesWin32Taskbar)
        {
            Subscribe(
                TaskbarNativeMethods.EventObjectShow,
                TaskbarNativeMethods.EventObjectShow,
                BackgroundWinEventPump.DefaultFlags,
                static e => TaskbarCornerReveal.IsTaskbarClass(ClassNameOf(e.Window)));
            Subscribe(
                TaskbarNativeMethods.EventObjectLocationChange,
                TaskbarNativeMethods.EventObjectLocationChange,
                BackgroundWinEventPump.DefaultFlags,
                static e => TaskbarCornerReveal.IsTaskbarClass(ClassNameOf(e.Window)));
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settleTimer.Stop();
        RestorePendingAutoHide();
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
        _subscriptions.Clear();
    }

    private void Subscribe(uint eventMin, uint eventMax, uint flags, Func<WinEventMessage, bool>? filter = null)
    {
        var subscription = _pump.Subscribe(
            eventMin,
            eventMax,
            e => e.ChildId == 0 && e.ObjectId == ObjidWindow && e.Window != 0 && (filter?.Invoke(e) ?? true),
            OnBackgroundEvent,
            flags: flags);
        if (subscription.IsActive)
        {
            _subscriptions.Add(subscription);
        }
        else
        {
            subscription.Dispose();
        }
    }

    private void OnBackgroundEvent(WinEventMessage message)
    {
        if (Volatile.Read(ref _disposed) != 0 || _dispatcher.HasShutdownStarted)
        {
            return;
        }

        var receivedAt = Environment.TickCount64;
        var inputTick = message.EventType == DockNativeMethods.EventSystemMinimizeStart
            ? ShellSurfaceNativeMethods.GetLastInputTick()
            : null;
        _dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (message.EventType == DockNativeMethods.EventSystemMinimizeStart)
            {
                OnMinimizeStarted(message.Window, receivedAt, inputTick);
                return;
            }

            if (message.EventType == DockNativeMethods.EventSystemMinimizeEnd)
            {
                // The window is about to be restored.
                CancelPendingMinimize();
                return;
            }

            if (_minimizingWindow != 0 && message.EventType == DockNativeMethods.EventSystemForeground)
            {
                if (TaskbarCornerReveal.IsTaskbarClass(ClassNameOf(message.Window)))
                {
                    if (!_settleTimer.IsEnabled) _settleTimer.Start();
                }
                else if (!_usesWin32Taskbar && message.Window != _minimizingWindow)
                {
                    CancelPendingMinimize();
                }
            }

            if (_usesWin32Taskbar)
            {
                if (_minimizingWindow != 0
                    && message.EventType is TaskbarNativeMethods.EventObjectShow or TaskbarNativeMethods.EventObjectLocationChange
                    && TaskbarCornerReveal.IsTaskbarClass(ClassNameOf(message.Window)))
                {
                    _settleTimer.Start();
                }
            }
        });
    }

    private void OnMinimizeStarted(nint window, long receivedAt, uint? inputTick)
    {
        if (_suspended || !inputTick.HasValue || Environment.TickCount64 - receivedAt > TaskbarPassiveFocusRules.MinimizeGraceWindowMs)
        {
            return;
        }

        var className = ClassNameOf(window);
        var isShellOrTaskbar = ShellSurfaceWindows.IsShellSurface(className)
            || TaskbarCornerReveal.IsTaskbarClass(className);
        var taskbars = TaskbarAdapter.FindTaskbars();
        var pointerInTaskbar = IsPointerInAnyTaskbar(taskbars);
        if (!TaskbarPassiveFocusRules.ShouldRecordMinimize(isShellOrTaskbar, pointerInTaskbar)
            || !WindowCatalog.ShouldInclude(window, DockNativeMethods.GetShellWindow()))
        {
            return;
        }

        _minimizingWindow = window;
        _lastMinimizeTick = receivedAt;
        _inputTickAtMinimize = inputTick;
        _win32RetractionStarted = false;
        _collapsedTaskbarsAtMinimize.Clear();
        if (_usesWin32Taskbar)
        {
            foreach (var taskbar in taskbars)
            {
                if (TryGetTaskbarCollapsedState(taskbar, out var collapsed) && collapsed
                    && DockNativeMethods.GetWindowThreadProcessId(taskbar, out var processId) != 0)
                {
                    _collapsedTaskbarsAtMinimize[taskbar] = processId;
                }
            }
        }
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    private void CancelPendingMinimize()
    {
        _minimizingWindow = 0;
        _win32RetractionStarted = false;
        RestorePendingAutoHide();
        _collapsedTaskbarsAtMinimize.Clear();
        _settleTimer.Stop();
    }

    private void RestorePendingAutoHide()
    {
        var taskbar = _autoHideRestoreWindow;
        _autoHideRestoreWindow = 0;
        if (taskbar != 0)
        {
            TaskbarNativeMethods.SetAutoHideState(taskbar, true);
        }
    }

    private void TryResetWin32AutoHide(nint taskbar)
    {
        // Explorer ignores a repeated ABS_AUTOHIDE; a brief off/on cycle recomputes the collapsed position.
        if (_autoHideRestoreWindow != 0 || !TaskbarNativeMethods.SetAutoHideState(taskbar, false))
        {
            return;
        }

        _autoHideRestoreWindow = taskbar;
        _settleTimer.Start();
    }

    private void TryRecoverPassiveTaskbarFocus()
    {
        if (_suspended) return;
        if (_minimizingWindow == 0)
        {
            return;
        }

        var elapsedMs = Environment.TickCount64 - _lastMinimizeTick;
        if (elapsedMs > TaskbarPassiveFocusRules.MinimizeGraceWindowMs)
        {
            CancelPendingMinimize();
            return;
        }

        if (_usesWin32Taskbar && !_isFullHideActive())
        {
            TryRetractWin32Taskbar(elapsedMs);
            return;
        }

        TryRecoverTaskbarForeground(elapsedMs);
    }

    private void TryRecoverTaskbarForeground(long elapsedMs)
    {
        var foreground = DockNativeMethods.GetForegroundWindow();
        if (foreground == 0 || !TaskbarCornerReveal.IsTaskbarClass(ClassNameOf(foreground)))
        {
            return;
        }

        var autoHideOn = TaskbarAdapter.IsWindowsAutoHideOn() || _isFullHideActive();
        if (!autoHideOn)
        {
            return;
        }

        var shellWindow = DockNativeMethods.GetShellWindow();
        var inputTick = _inputTickAtMinimize;
        var hasNewInput = !inputTick.HasValue || inputTick != ShellSurfaceNativeMethods.GetLastInputTick();
        var isIconic = DockNativeMethods.IsIconic(_minimizingWindow);
        if (!isIconic && !hasNewInput)
        {
            _settleTimer.Start();
        }
        var input = new TaskbarPassiveFocusInput(
            IsTaskbarForeground: true,
            AutoHideEnabled: autoHideOn,
            ElapsedSinceMinimizeMs: elapsedMs,
            MinimizedWindowStillIconic: isIconic,
            HasNewUserInput: hasNewInput,
            HasVisibleApplicationWindow: isIconic && !hasNewInput && HasVisibleApplicationWindow(shellWindow),
            PointerInTaskbarOrEdge: IsPointerNearTaskbar(foreground),
            AnyModifierHeld: ShellSurfaceNativeMethods.HasHeldModifier(),
            AnyMouseButtonDown: ShellSurfaceNativeMethods.IsAnyMouseButtonPressed(),
            HasAttentionFlash: _hasAttentionFlash(),
            SystemPopupOpen: ShellSurfaceNativeMethods.IsStartMenuForeground()
                || ShellSurfaceNativeMethods.IsQuickSettingsVisible());
        if (!TaskbarPassiveFocusRules.ShouldRestoreDesktopFocus(input) || inputTick is not { } recordedInput)
        {
            if (hasNewInput)
            {
                CancelPendingMinimize();
            }
            return;
        }

        var minimizedWindow = _minimizingWindow;
        var deadline = _lastMinimizeTick + TaskbarPassiveFocusRules.MinimizeGraceWindowMs;
        CancelPendingMinimize();
        TryReturnFocusToDesktop(foreground, shellWindow, minimizedWindow, recordedInput, deadline);
    }

    private void TryRetractWin32Taskbar(long elapsedMs)
    {
        if (!_isSmartHideActive())
        {
            CancelPendingMinimize();
            return;
        }

        var autoHideOn = TaskbarAdapter.IsWindowsAutoHideOn();
        var inputTick = _inputTickAtMinimize;
        var hasNewInput = !inputTick.HasValue || inputTick != ShellSurfaceNativeMethods.GetLastInputTick();
        var isIconic = DockNativeMethods.IsIconic(_minimizingWindow);
        var taskbars = TaskbarAdapter.FindTaskbars();
        var input = new TaskbarPassiveFocusInput(
            IsTaskbarForeground: false,
            AutoHideEnabled: autoHideOn,
            ElapsedSinceMinimizeMs: elapsedMs,
            MinimizedWindowStillIconic: isIconic,
            HasNewUserInput: hasNewInput,
            HasVisibleApplicationWindow: isIconic && !hasNewInput && HasVisibleApplicationWindow(DockNativeMethods.GetShellWindow()),
            PointerInTaskbarOrEdge: taskbars.Any(IsPointerNearTaskbar),
            AnyModifierHeld: ShellSurfaceNativeMethods.HasHeldModifier(),
            AnyMouseButtonDown: ShellSurfaceNativeMethods.IsAnyMouseButtonPressed(),
            HasAttentionFlash: _hasAttentionFlash(),
            SystemPopupOpen: ShellSurfaceNativeMethods.IsStartMenuForeground()
                || ShellSurfaceNativeMethods.IsQuickSettingsVisible());
        if (!_win32RetractionStarted
            && TaskbarPassiveFocusRules.ShouldRetractTaskbarAfterMinimize(input)
            && taskbars.Any(taskbar =>
                _collapsedTaskbarsAtMinimize.TryGetValue(taskbar, out var processId)
                && DockNativeMethods.GetWindowThreadProcessId(taskbar, out var currentProcessId) != 0
                && processId == currentProcessId
                && TryGetTaskbarCollapsedState(taskbar, out var collapsed)
                && !collapsed))
        {
            _win32RetractionStarted = true;
            TryResetWin32AutoHide(taskbars[0]);
        }

        if (hasNewInput || elapsedMs >= TaskbarPassiveFocusRules.MinimizeGraceWindowMs)
        {
            CancelPendingMinimize();
        }
        else
        {
            _settleTimer.Start();
        }
    }

    private static bool HasVisibleApplicationWindow(nint shellWindow)
    {
        var found = false;
        DockNativeMethods.EnumWindows((window, _) =>
        {
            found = !DockNativeMethods.IsIconic(window)
                && WindowCatalog.ShouldInclude(window, shellWindow)
                && !ShellSurfaceWindows.IsShellSurface(ClassNameOf(window));
            return !found;
        }, 0);
        return found;
    }

    private void TryReturnFocusToDesktop(nint taskbarWindow, nint shellWindow, nint minimizedWindow, uint inputTick, long deadline)
    {
        if (shellWindow == 0)
        {
            shellWindow = NativeMethods.FindWindowW("Progman", null);
        }
        if (shellWindow != 0 && shellWindow != taskbarWindow
            && !ShellSurfaceNativeMethods.IsWindowElevated(taskbarWindow)
            && DockNativeMethods.GetForegroundWindow() == taskbarWindow
            && inputTick == ShellSurfaceNativeMethods.GetLastInputTick()
            && !DockNativeMethods.SetForegroundWindow(shellWindow)
            && Interlocked.CompareExchange(ref _desktopFocusPending, 1, 0) == 0)
        {
            _ = Task.Run(() => TryFocusDesktopViewAsync(taskbarWindow, shellWindow, minimizedWindow, inputTick, deadline));
        }
    }

    private async Task TryFocusDesktopViewAsync(nint taskbarWindow, nint shellWindow, nint minimizedWindow, uint inputTick, long deadline)
    {
        try
        {
            if (!StillWaitingForDesktop(taskbarWindow, minimizedWindow, inputTick, deadline))
            {
                return;
            }

            var desktop = DesktopSurfaceWatcher.FindDesktopSurfaceWindow(out var explorerProcessId);
            DockNativeMethods.GetWindowThreadProcessId(taskbarWindow, out var taskbarProcessId);
            if (desktop == 0 || explorerProcessId == 0 || explorerProcessId != taskbarProcessId)
            {
                return;
            }

            var view = NativeMethods.FindWindowExW(desktop, 0, "SHELLDLL_DefView", null);
            var icons = view == 0 ? 0 : NativeMethods.FindWindowExW(view, 0, "SysListView32", null);
            var focusWindow = icons != 0 && DockNativeMethods.IsWindowVisible(icons) ? icons : view;
            if (focusWindow == 0 || !DockNativeMethods.IsWindowVisible(focusWindow))
            {
                return;
            }

            // Explorer's desktop view remains visible when the native icon list is hidden.
            // A stalled provider keeps this one attempt pending without blocking the UI.
            var element = AutomationElement.FromHandle(focusWindow);
            if (StillWaitingForDesktop(taskbarWindow, minimizedWindow, inputTick, deadline)
                && !HasVisibleApplicationWindow(shellWindow)
                && !await _dispatcher.InvokeAsync(_hasAttentionFlash, DispatcherPriority.Input)
                && StillWaitingForDesktop(taskbarWindow, minimizedWindow, inputTick, deadline))
            {
                element.SetFocus();
            }
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException
            or ArgumentException or COMException or OperationCanceledException)
        {
        }
        finally
        {
            Volatile.Write(ref _desktopFocusPending, 0);
        }
    }

    private bool StillWaitingForDesktop(nint taskbarWindow, nint minimizedWindow, uint inputTick, long deadline) =>
        Volatile.Read(ref _disposed) == 0
        && !_suspended
        && Environment.TickCount64 <= deadline
        && DockNativeMethods.GetForegroundWindow() == taskbarWindow
        && DockNativeMethods.IsIconic(minimizedWindow)
        && inputTick == ShellSurfaceNativeMethods.GetLastInputTick()
        && !IsPointerNearTaskbar(taskbarWindow)
        && !ShellSurfaceNativeMethods.HasHeldModifier()
        && !ShellSurfaceNativeMethods.IsAnyMouseButtonPressed()
        && !ShellSurfaceNativeMethods.IsStartMenuForeground()
        && !ShellSurfaceNativeMethods.IsQuickSettingsVisible();

    private static bool IsPointerNearTaskbar(nint taskbarWindow)
    {
        DockNativeMethods.GetCursorPos(out var cursor);
        PixelRect taskbarBounds = default;
        if (DockNativeMethods.GetWindowRect(taskbarWindow, out var bounds))
        {
            taskbarBounds = new PixelRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        }

        var monitorBounds = ResolveMonitorBounds(taskbarWindow);
        var edge = TaskbarEdgeGuard.InferNativeTaskbarEdge(monitorBounds, taskbarBounds) ?? DockEdge.Bottom;
        return TaskbarPassiveFocusRules.IsPointerNearTaskbarOrEdge(cursor.X, cursor.Y, taskbarBounds, monitorBounds, edge);
    }

    private static bool TryGetTaskbarCollapsedState(nint window, out bool collapsed)
    {
        collapsed = false;
        if (!DockNativeMethods.IsWindowVisible(window) || NativeMethods.IsWindowCloaked(window))
        {
            collapsed = true;
            return true;
        }
        if (!DockNativeMethods.GetWindowRect(window, out var bounds))
        {
            return false;
        }

        PixelRect taskbarBounds = new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        var monitorBounds = ResolveMonitorBounds(window);
        if (!monitorBounds.HasArea)
        {
            return false;
        }
        var edge = TaskbarEdgeGuard.InferNativeTaskbarEdge(monitorBounds, taskbarBounds) ?? DockEdge.Bottom;
        collapsed = TaskbarLayoutRules.IsCollapsedAutoHideTaskbar(taskbarBounds, monitorBounds, edge);
        return true;
    }

    private static bool IsPointerInAnyTaskbar(IReadOnlyList<nint> taskbars)
    {
        DockNativeMethods.GetCursorPos(out var cursor);
        foreach (var taskbar in taskbars)
        {
            if (DockNativeMethods.IsWindowVisible(taskbar)
                && DockNativeMethods.GetWindowRect(taskbar, out var rect)
                && cursor.X >= rect.Left && cursor.X < rect.Right
                && cursor.Y >= rect.Top && cursor.Y < rect.Bottom)
            {
                return true;
            }
        }
        return false;
    }

    private static PixelRect ResolveMonitorBounds(nint window)
    {
        var handle = DockNativeMethods.MonitorFromWindow(window, DockNativeMethods.MonitorDefaultToNearest);
        foreach (var monitor in MonitorCatalog.GetAll())
        {
            if (monitor.MonitorHandle == handle)
            {
                return monitor.Bounds;
            }
        }
        return default;
    }

    private static string ClassNameOf(nint window)
    {
        var buffer = new StringBuilder(64);
        return DockNativeMethods.GetClassNameW(window, buffer, buffer.Capacity) > 0
            ? buffer.ToString()
            : string.Empty;
    }
}

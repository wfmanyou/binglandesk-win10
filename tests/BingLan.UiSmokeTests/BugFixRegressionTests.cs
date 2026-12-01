using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using BingLan.App;
using BingLan.App.Dock;
using BingLan.App.Interop;
using BingLan.App.Services;
using BingLan.App.Taskbar;
using BingLan.App.Tray;
using BingLan.App.Windows;
using BingLan.Core.Dock;
using BingLan.Core.Models;
using BingLan.Core.Taskbar;
using BingLan.Core.TopBar;

/// <summary>
/// Regression tests for PR-2 fixes: background WinEvent pump & non-Explorer event burst
/// filtering, LauncherPanelWindow GC collection after close, bad-directory watcher resilience,
/// mixed-DPI + negative-coordinate placement, WidgetCoordinator.Dispose cleanup, and
/// UiDiagnostics untracked description text.
/// </summary>
internal static class BugFixRegressionTests
{
    internal static void TraySystemPanelLiveRegression()
    {
        var tray = WaitForTask(TrayReader.ReadSnapshotAsync());
        var network = tray.Entries.FirstOrDefault(entry =>
            entry.Name.Contains("网络", StringComparison.Ordinal)
            || entry.Name.Contains("Network", StringComparison.OrdinalIgnoreCase)
            || entry.Name.Contains("Internet", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("未找到系统网络托盘按钮");
        var volume = tray.Entries.FirstOrDefault(entry =>
            entry.Name.Contains("音量", StringComparison.Ordinal)
            || entry.Name.Contains("扬声器", StringComparison.Ordinal)
            || entry.Name.Contains("Volume", StringComparison.OrdinalIgnoreCase)
            || entry.Name.Contains("Speaker", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("未找到系统音量托盘按钮");
        var directory = Path.Combine(Path.GetTempPath(), "BingLan-Verify", "tray-panels");
        Directory.CreateDirectory(directory);
        foreach (var (kind, entry) in new[] { ("network", network), ("volume", volume) })
        {
            System.Windows.Forms.SendKeys.SendWait("{ESC}");
            Thread.Sleep(300);
            var before = DockNativeMethods.GetForegroundWindow();
            var result = WaitForTask(TrayReader.InvokeAsync(entry.Identity, displayedEntry: entry));
            Thread.Sleep(1200);
            var foreground = DockNativeMethods.GetForegroundWindow();
            var process = ShellSurfaceNativeMethods.ProcessNameOf(foreground);
            var titleBuilder = new System.Text.StringBuilder(256);
            DockNativeMethods.GetWindowTextW(foreground, titleBuilder, titleBuilder.Capacity);
            var title = titleBuilder.ToString();
            Console.WriteLine($"Tray {kind}: name={entry.Name.Replace("\n", " / ")}, result={result}, foreground={foreground:X}, process={process}, title={title}");
            var bounds = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
            using var bitmap = new System.Drawing.Bitmap(bounds.Width, bounds.Height);
            using var graphics = System.Drawing.Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
            bitmap.Save(Path.Combine(directory, $"{kind}.png"));
            Check(result == "invoked", $"{kind} 托盘按钮应完成系统面板动作");
            var expectedTitle = kind == "network"
                ? title.Contains("网络", StringComparison.Ordinal) || title.Contains("Network", StringComparison.OrdinalIgnoreCase)
                : title.Contains("声音", StringComparison.Ordinal) || title.Contains("Sound", StringComparison.OrdinalIgnoreCase);
            // The button now opens Explorer's own flyout; the Settings app remains an
            // acceptable fallback when the native surface is unavailable.
            var settingsPanel = process is ("SystemSettings" or "ApplicationFrameHost") && expectedTitle;
            var explorerFlyout = process is ("ShellExperienceHost" or "explorer");
            Check(foreground != 0 && foreground != before && (settingsPanel || explorerFlyout),
                $"{kind} 托盘按钮应打开对应系统面板");
            System.Windows.Forms.SendKeys.SendWait("{ESC}");
            Thread.Sleep(400);
        }
    }

    internal static void TaskbarGuardLiveRegression()
    {
        var runningBingLan = Process.GetProcessesByName("BingLan")
            .Where(process => process.Id != Environment.ProcessId).ToArray();
        Check(runningBingLan.Length == 0,
            $"请先关闭正在运行的冰蓝主程序（{string.Join(",", runningBingLan.Select(process => process.Id))}）");
        var windows = new TaskbarFullHideWindows();
        var (primary, pid, started, bars) = windows.Read();
        Check(primary != 0 && bars.Length > 0, "未找到 Windows 任务栏");
        var originalFlags = TaskbarFullHideWindows.ReadFlags(primary);
        var original = bars.Select(window => (Window: window, Visible: IsWindowVisible(window), Enabled: IsWindowEnabled(window))).ToArray();
        using var host = Process.GetCurrentProcess();
        var journal = new TaskbarFullHideJournal(TaskbarFullHideJournal.CurrentSchemaVersion, Guid.NewGuid(),
            host.Id, host.StartTime.ToUniversalTime().Ticks, originalFlags,
            new TaskbarFullHideShell(pid, started, bars.Select(window => (long)window).ToArray()));
        Check(TaskbarFullHideRecovery.Write(journal), "存在未处理的任务栏恢复记录，拒绝覆盖");
        using var ready = TaskbarFullHideRecovery.CreateReadyEvent(journal.RunId);
        using var stop = TaskbarFullHideRecovery.CreateStopEvent(journal.RunId);
        Process? guard = null;
        try
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, TaskbarFullHideRecovery.GuardImageName))
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(TaskbarFullHideRecovery.GuardSwitch);
            start.ArgumentList.Add(journal.RunId.ToString("N"));
            guard = Process.Start(start) ?? throw new InvalidOperationException("守护进程未启动");
            Check(ready.WaitOne(3000), "守护进程未发出就绪信号");
            foreach (var window in bars)
            {
                EnableWindow(window, true);
                ShowWindow(window, SwShowNoActivate);
            }
            var deadline = Environment.TickCount64 + 2000;
            while (Environment.TickCount64 < deadline
                && bars.Any(window => IsWindowVisible(window) || IsWindowEnabled(window)))
                Thread.Sleep(25);
            Check(bars.All(window => !IsWindowVisible(window) && !IsWindowEnabled(window)),
                "100 毫秒守护未能持续隐藏并禁用任务栏输入");
            var prepareTaskbar = ShellSurfaceService.PrepareTaskbar;
            try
            {
                ShellSurfaceService.PrepareTaskbar = () =>
                {
                    Check(ShellSurfaceService.IsShellMenuInteractionActive,
                        "开始菜单命令等待期间必须保持 Dock 交互仲裁");
                    return Task.FromResult<TaskbarFullHideController.Reveal?>(new(null, ready: true, strict: true));
                };
                var opened = WaitForTask(ShellSurfaceService.ToggleStartMenuAsync());
                var startDeadline = Environment.TickCount64 + 2000;
                while (!ShellSurfaceNativeMethods.IsStartMenuForeground() && Environment.TickCount64 < startDeadline)
                    Thread.Sleep(25);
                Check(opened == ShellSurfaceResult.Opened && ShellSurfaceNativeMethods.IsStartMenuForeground(),
                    "完全隐藏模式下 Dock 开始按钮应直接打开系统开始菜单");
                Check(bars.All(window => !IsWindowVisible(window)), "开始菜单打开时任务栏不得出现");
                System.Windows.Forms.SendKeys.SendWait("{ESC}");
                var closeDeadline = Environment.TickCount64 + 2000;
                while (ShellSurfaceNativeMethods.IsStartMenuForeground() && Environment.TickCount64 < closeDeadline)
                {
                    System.Windows.Forms.SendKeys.SendWait("{ESC}");
                    Thread.Sleep(50);
                }
                Thread.Sleep(300);

                // The physical Ctrl+Esc path must remain usable too; only Explorer's
                // taskbar is owned by the guard, never the native Start surface.
                Check(ShellSurfaceNativeMethods.OpenStartMenu(), "Ctrl+Esc 注入失败");
                startDeadline = Environment.TickCount64 + 2000;
                while (!ShellSurfaceNativeMethods.IsStartMenuForeground() && Environment.TickCount64 < startDeadline)
                    Thread.Sleep(25);
                Check(ShellSurfaceNativeMethods.IsStartMenuForeground()
                    && bars.All(window => !IsWindowVisible(window)),
                    "Ctrl+Esc 后开始菜单应可用且任务栏保持隐藏");
                System.Windows.Forms.SendKeys.SendWait("{ESC}");
                closeDeadline = Environment.TickCount64 + 2000;
                while (ShellSurfaceNativeMethods.IsStartMenuForeground() && Environment.TickCount64 < closeDeadline)
                {
                    System.Windows.Forms.SendKeys.SendWait("{ESC}");
                    Thread.Sleep(50);
                }

                var quickLink = WaitForTask(ShellSurfaceService.OpenQuickLinkMenuAsync());
                closeDeadline = Environment.TickCount64 + 2000;
                while (Environment.TickCount64 < closeDeadline
                    && ShellSurfaceNativeMethods.ClassNameOf(DockNativeMethods.GetForegroundWindow()) is not ("LauncherTipWnd" or "LauncherTipContextMenu"))
                    Thread.Sleep(25);
                var foreground = DockNativeMethods.GetForegroundWindow();
                var foregroundClass = ShellSurfaceNativeMethods.ClassNameOf(foreground);
                Console.WriteLine($"Win+X: result={quickLink}, foreground={foreground:X}, class={foregroundClass}, process={ShellSurfaceNativeMethods.ProcessNameOf(foreground)}, bars={string.Join(",", bars.Select(window => $"{window:X}:{IsWindowVisible(window)}"))}");
                Check(quickLink == ShellSurfaceResult.Opened
                    && foregroundClass is "LauncherTipWnd" or "LauncherTipContextMenu"
                    && bars.All(window => !IsWindowVisible(window)),
                    "Dock 右键 Win+X 应打开原生菜单且任务栏保持隐藏");
                Check(!ShellSurfaceService.IsShellMenuInteractionActive, "右键命令完成后必须释放交互仲裁");
                System.Windows.Forms.SendKeys.SendWait("{ESC}");
                Thread.Sleep(300);
            }
            finally { ShellSurfaceService.PrepareTaskbar = prepareTaskbar; }
            var tray = WaitForTask(TrayReader.ReadSnapshotAsync());
            if (tray is { Entries.Length: > 0 })
                Check(tray.Entries.Any(entry => entry.Thumbnail is not null), "任务栏隐藏后托盘图标仍应可读取");
            stop.Set();
            Check(guard.WaitForExit(3000), "停止信号未能及时结束守护进程");
            Check(TaskbarFullHideRecovery.Restore(journal, attempts: 30), "停止后未能恢复任务栏");
            Thread.Sleep(TaskbarFullHideRecovery.GuardPollIntervalMs * 3);
            Check(original.All(state => IsWindowVisible(state.Window) == state.Visible
                && IsWindowEnabled(state.Window) == state.Enabled),
                $"停止后守护仍在修改任务栏（{string.Join(",", original.Select(state =>
                    $"{state.Window:X}:{state.Visible}/{IsWindowVisible(state.Window)}:{state.Enabled}/{IsWindowEnabled(state.Window)}"))}）");
        }
        finally
        {
            System.Windows.Forms.SendKeys.SendWait("{ESC}");
            stop.Set();
            if (guard is { HasExited: false } && !guard.WaitForExit(3000))
            {
                guard.Kill(entireProcessTree: true);
                guard.WaitForExit(3000);
            }
            guard?.Dispose();
            TaskbarFullHideRecovery.Restore(journal, attempts: 30);
            foreach (var state in original)
            {
                EnableWindow(state.Window, state.Enabled);
                ShowWindow(state.Window, state.Visible ? SwShowNoActivate : SwHide);
            }
            var data = new TaskbarNativeMethods.AppBarData
            {
                Size = (uint)Marshal.SizeOf<TaskbarNativeMethods.AppBarData>(),
                Window = primary,
                Parameter = (nint)originalFlags
            };
            TaskbarNativeMethods.SHAppBarMessage(TaskbarNativeMethods.AbmSetState, ref data);
        }
    }

    private static T WaitForTask<T>(Task<T> task)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (!task.IsCompleted && Environment.TickCount64 < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
        Check(task.IsCompleted, "异步菜单或托盘读取未在期限内完成");
        return task.GetAwaiter().GetResult();
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(int x, int y);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, nint x, nint y, nint width, nint height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        internal int Left, Top, Right, Bottom;
        public override string ToString() => $"{Left},{Top},{Right},{Bottom}";
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out WindowRect bounds);

    private static WindowRect GetTaskbarRect(nint window)
    {
        GetWindowRect(window, out var bounds);
        return bounds;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool enabled);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

    internal static void Run(Action<Window> show, Action pump, Action<Func<bool>, string> pumpUntil)
    {        TestBackgroundWinEventPumpLifecycle();
        TestDesktopSurfaceWatcherNormalModeHasNoGlobalShowHookAndFiltersStorms(show, pump);
        TestTaskbarAdapterFiltersChildWinEvents(show, pump);
        TestLauncherPanelWindowCollectsAfterClose(show, pump);
        TestFileMappingWatchServiceSkipsBadDirectoryAndWatchesValidOnes(pump, pumpUntil);
        TestFileMappingWatchServiceRunsDuringAttributeChanges(pumpUntil);
        TestMixedDpiAndNegativeOffsetPlacementRules();
        TestBoxMarqueePhysicalPlacement(pump, pumpUntil);
        TestWidgetCoordinatorDisposeStopsTimerAndDisposesServices(pump, pumpUntil);
        TestUiDiagnosticsUntrackedDescription();
        TestUiDiagnosticsKeepsSystemEventsHealthy(pump, pumpUntil);
        TestInteractiveQaCleanDesktopIsolation(pump);
        TestTaskbarAdapterDisposeSerializesInFlightAutoHideWrite(pump, pumpUntil);
        TestTaskbarAdapterReconcileSerializesWithSystemDefaultSwitch(pump, pumpUntil);
        TestTaskbarAdapterCompetitorTakeoverKeepsCheckpointUntilRollbackSucceeds(pump, pumpUntil);
        TestBackgroundWinEventPumpRetiringThreadDoesNotConsumeNewThreadQueue();
    }

    private static void TestBackgroundWinEventPumpLifecycle()
    {
        using var pump = new BackgroundWinEventPump();
        Check(!pump.IsRunning && pump.ActiveHookCount == 0, "零订阅时后台 WinEvent 泵不应启动线程");

        var sub = pump.Subscribe(
            DockNativeMethods.EventSystemForeground,
            DockNativeMethods.EventSystemForeground,
            static m => m.ChildId == 0,
            static _ => { });
        try
        {
            Check(sub.IsActive, "有效订阅应成功安装钩子");
            Check(pump.IsRunning && pump.ActiveHookCount == 1, "存在订阅时后台泵线程应运行且计数为 1");
        }
        finally
        {
            sub.Dispose();
        }

        Check(!pump.IsRunning && pump.ActiveHookCount == 0, "最后一个订阅释放后后台泵应自动退出线程");

        // Verify the pump restarts cleanly on a subsequent subscription.
        using var sub2 = pump.Subscribe(
            DockNativeMethods.EventSystemForeground,
            DockNativeMethods.EventSystemForeground,
            static m => m.ChildId == 0,
            static _ => { });
        Check(sub2.IsActive && pump.IsRunning && pump.ActiveHookCount == 1, "再次订阅应能重新拉起后台泵");
    }

    private static void TestDesktopSurfaceWatcherNormalModeHasNoGlobalShowHookAndFiltersStorms(
        Action<Window> show,
        Action pump)
    {
        using var bgPump = new BackgroundWinEventPump();
        var watcher = new DesktopSurfaceWatcher(() => [], bgPump);
        var host = new Window
        {
            Width = 240,
            Height = 160,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        show(host);
        var hwnd = new WindowInteropHelper(host).Handle;
        using var child = new HwndSource(new HwndSourceParameters("冰蓝PR2测试子控件", 32, 20)
        {
            ParentWindow = hwnd,
            WindowStyle = unchecked((int)(NativeMethods.WsChild | 0x10000000))
        });

        try
        {
            watcher.Start();
            pump();

            // Normal mode listens for Explorer object events through its process-scoped hook.
            Check(!watcher.HasRaisedGlobalObjectHook, "常态不得安装显示桌面专用的全局窗口钩子");

            var desktopReorder = new WinEventMessage(
                DockNativeMethods.EventObjectReorder, DockNativeMethods.GetDesktopWindow(), -4, 0, 0, 0);
            var childReorder = new WinEventMessage(DockNativeMethods.EventObjectReorder, hwnd, -4, 0, 0, 0);
            Check(DesktopSurfaceWatcher.ShouldForwardRaisedObjectEvent(desktopReorder, 0),
                "卡片提升期间应检查桌面根窗口的 Z 序变化，即使外部应用未激活");
            Check(!DesktopSurfaceWatcher.ShouldForwardRaisedObjectEvent(childReorder, 0),
                "应用内部控件的排序事件不应触发桌面层检查");

            // Simulate 5,000 high-frequency Taskmgr-style child/UIA EVENT_OBJECT_SHOW notifications:
            // every single one must be dropped on the background filter before touching UI.
            var passed = 0;
            for (var i = 0; i < 5_000; i++)
            {
                var nonWindowObj = new WinEventMessage(
                    DockNativeMethods.EventObjectShow, hwnd, -4, 0, 0, (uint)i);
                var childItem = new WinEventMessage(
                    DockNativeMethods.EventObjectShow, hwnd, 0, 1, 0, (uint)i);
                var childControl = new WinEventMessage(
                    DockNativeMethods.EventObjectShow, child.Handle, 0, 0, 0, (uint)i);

                if (DesktopSurfaceWatcher.ShouldForwardRaisedObjectEvent(nonWindowObj, 0)
                    || DesktopSurfaceWatcher.ShouldForwardRaisedObjectEvent(childItem, 0)
                    || DesktopSurfaceWatcher.ShouldForwardRaisedObjectEvent(childControl, 0)
                    || DesktopSurfaceWatcher.ShouldForwardShellObjectEvent(nonWindowObj)
                    || DesktopSurfaceWatcher.ShouldForwardShellObjectEvent(childItem)
                    || DesktopSurfaceWatcher.ShouldForwardShellObjectEvent(childControl))
                {
                    passed++;
                }
            }
            Check(passed == 0, $"高频子对象/子控件 EVENT_OBJECT_SHOW 必须 100% 在后台过滤，实际放行 {passed} 次");

            // Verify Explorer PID rebinding works without leaking hooks.
            var originalPid = watcher.ShellHookProcessId;
            watcher.RefreshShellShowHook((uint)Environment.ProcessId);
            Check(watcher.ShellHookProcessId == (uint)Environment.ProcessId, "Explorer PID 变更时应能重绑进程级钩子");
            watcher.RefreshShellShowHook(originalPid);
        }
        finally
        {
            watcher.Dispose();
            host.Close();
            pump();
        }

        Check(!bgPump.IsRunning && bgPump.ActiveHookCount == 0, "DesktopSurfaceWatcher 释放后后台泵应清空钩子并退出");
    }

    private static void TestTaskbarAdapterFiltersChildWinEvents(Action<Window> show, Action pump)
    {
        var host = new Window
        {
            Width = 200,
            Height = 140,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        show(host);
        var hwnd = new WindowInteropHelper(host).Handle;
        using var child = new HwndSource(new HwndSourceParameters("冰蓝任务栏测试子控件", 20, 20)
        {
            ParentWindow = hwnd,
            WindowStyle = unchecked((int)(NativeMethods.WsChild | 0x10000000))
        });

        try
        {
            Check(!TaskbarAdapter.ShouldForwardWinEvent(
                    new WinEventMessage(TaskbarNativeMethods.EventObjectShow, hwnd, -4, 0, 0, 0)),
                "非窗口对象 EVENT_OBJECT_SHOW 应被 TaskbarAdapter 过滤");
            Check(!TaskbarAdapter.ShouldForwardWinEvent(
                    new WinEventMessage(TaskbarNativeMethods.EventObjectShow, hwnd, 0, 1, 0, 0)),
                "非零 childId 的 EVENT_OBJECT_SHOW 应被 TaskbarAdapter 过滤");
            Check(!TaskbarAdapter.ShouldForwardWinEvent(
                    new WinEventMessage(TaskbarNativeMethods.EventObjectShow, child.Handle, 0, 0, 0, 0)),
                "子窗口控件的 EVENT_OBJECT_SHOW 应被 TaskbarAdapter 过滤");
            Check(TaskbarAdapter.ShouldForwardWinEvent(
                    new WinEventMessage(TaskbarNativeMethods.EventObjectShow, hwnd, 0, 0, 0, 0)),
                "顶层窗口的 EVENT_OBJECT_SHOW 应通过 TaskbarAdapter 过滤");
        }
        finally
        {
            host.Close();
            pump();
        }
    }

    private static void TestLauncherPanelWindowCollectsAfterClose(Action<Window> show, Action pump)
    {
        var weakRef = CreateOpenAndCloseLauncherPanel(show, pump);

        // Give WPF dispatcher (including SystemIdle cleanup) and GC multiple full passes
        // to collect the closed window. Never call weakRef.TryGetTarget(out _) in the same
        // frame as GC.Collect: its address-exposed discard slot stays rooted by RyuJIT for
        // the whole method lifetime.
        for (var pass = 0; pass < 6 && IsWeakTargetAlive(weakRef); pass++)
        {
            pump();
            DrainIdle();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            DrainIdle();
        }

        Check(!IsWeakTargetAlive(weakRef),
            "LauncherPanelWindow 关闭后必须可被 GC 回收（不得因 DependencyPropertyDescriptor.AddValueChanged 或未停定时器永久泄漏）");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsWeakTargetAlive<T>(WeakReference<T> weakRef) where T : class =>
        weakRef.TryGetTarget(out _);

    private static void DrainIdle()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.SystemIdle,
            new System.Windows.Threading.DispatcherOperationCallback(state =>
            {
                ((System.Windows.Threading.DispatcherFrame)state).Continue = false;
                return null;
            }),
            frame);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<LauncherPanelWindow> CreateOpenAndCloseLauncherPanel(
        Action<Window> show,
        Action pump)
    {
        var monitor = MonitorCatalog.GetAll().FirstOrDefault()
            ?? new MonitorSnapshot(0, @"\\.\DISPLAY1", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), true, 96);
        var entry = new LauncherPanelEntry(
            new TopBarSearchCandidate(TopBarSearchItemKind.File, "演示", "demo.txt", @"C:\demo.txt"),
            "桌面");
        var snapshot = new LauncherPanelSnapshot([entry], [], false);
        var panel = new LauncherPanelWindow(
            () => Task.FromResult(snapshot),
            static (_, _) => { },
            static () => Array.Empty<(Guid, string)>(),
            static (_, _) => Task.FromResult(string.Empty),
            0,
            monitor);
        show(panel);
        panel.SetStatusText("已复制路径：演示");
        pump();
        panel.Close();
        pump();
        return new WeakReference<LauncherPanelWindow>(panel);
    }

    private static void TestFileMappingWatchServiceSkipsBadDirectoryAndWatchesValidOnes(
        Action pump,
        Action<Func<bool>, string> pumpUntil)
    {
        var root = Path.Combine(Path.GetTempPath(), $"BingLan-watch-resilience-{Guid.NewGuid():N}");
        var validDir = Path.Combine(root, "valid");
        var missingDir = Path.Combine(root, "does-not-exist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(validDir);
        var seedFile = Path.Combine(validDir, "sample.txt");
        File.WriteAllText(seedFile, "ok");

        var sweepCount = 0;
        using var watcher = new FileMappingWatchService(
            () =>
            {
                Interlocked.Increment(ref sweepCount);
                return Task.CompletedTask;
            },
            static _ => Task.FromResult<IReadOnlySet<string>>(System.Collections.Frozen.FrozenSet<string>.Empty));
        try
        {
            // Place missing directory BEFORE valid directory: missing directory must NOT abort
            // watcher registration for subsequent valid directories.
            watcher.UpdateWatchedDirectories([missingDir, validDir]);
            pump();

            File.Delete(seedFile);
            pumpUntil(() => Volatile.Read(ref sweepCount) >= 1,
                "坏目录在前时，后续合法目录仍应建立 FileSystemWatcher 并触发删除清理回调");
        }
        finally
        {
            watcher.Dispose();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static void TestFileMappingWatchServiceRunsDuringAttributeChanges(
        Action<Func<bool>, string> pumpUntil)
    {
        var root = Directory.CreateTempSubdirectory("BingLan-watch-attribute-changes-");
        var existing = Path.Combine(root.FullName, "existing.txt");
        var added = Path.Combine(root.FullName, "added.txt");
        var removed = Path.Combine(root.FullName, "removed.txt");
        File.WriteAllText(existing, "");
        File.WriteAllText(removed, "");

        var swept = false;
        var imported = false;
        using var watcher = new FileMappingWatchService(
            () =>
            {
                swept = true;
                return Task.CompletedTask;
            },
            paths =>
            {
                imported |= paths.Contains(added, StringComparer.OrdinalIgnoreCase);
                return Task.FromResult<IReadOnlySet<string>>(System.Collections.Frozen.FrozenSet<string>.Empty);
            });
        var attributes = FileAttributes.Archive;
        var changes = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        changes.Tick += (_, _) =>
        {
            attributes = attributes == FileAttributes.Archive ? FileAttributes.Normal : FileAttributes.Archive;
            File.SetAttributes(existing, attributes);
            File.SetAttributes(added, attributes);
        };

        try
        {
            watcher.UpdateImportDirectories([root.FullName]);
            File.WriteAllText(added, "");
            File.Delete(removed);
            changes.Start();
            pumpUntil(() => swept && imported, "持续的桌面属性变化期间应完成清理和新项目导入");
        }
        finally
        {
            changes.Stop();
            watcher.Dispose();
            root.Delete(recursive: true);
        }
    }

    private static void TestMixedDpiAndNegativeOffsetPlacementRules()
    {
        // Primary 150% (2560x1440) + Secondary 100% (1920x1080) placed to the right with negative Y = -50.
        var monitors = new[]
        {
            new MonitorSnapshot(1, @"\\.\DISPLAY2",
                new PixelRect(0, 0, 2560, 1440), new PixelRect(0, 0, 2560, 1392), true, 144),
            new MonitorSnapshot(2, @"\\.\DISPLAY1",
                new PixelRect(2560, -50, 4480, 1030), new PixelRect(2560, -50, 4480, 990), false, 96)
        };

        var secondaryCard = new WindowPlacement { Left = 3900, Top = -40, Width = 360, Height = 300 };
        WidgetCoordinator.SanitizePlacement(secondaryCard, monitors);
        Check(Math.Abs(secondaryCard.Left - 3900) < 0.01 && Math.Abs(secondaryCard.Top - (-40)) < 0.01,
            $"混合 DPI + 负 Y 副屏卡片不应被 SanitizePlacement 错裁，实际 ({secondaryCard.Left}, {secondaryCard.Top})");

        var wildlyOffscreen = new WindowPlacement { Left = 99999, Top = -99999, Width = double.NaN, Height = 300 };
        WidgetCoordinator.SanitizePlacement(wildlyOffscreen, monitors);
        Check(double.IsFinite(wildlyOffscreen.Width) && wildlyOffscreen.Left < 4480 && wildlyOffscreen.Top >= -50,
            "极端越界或 NaN 位置仍应被安全钳制到多屏包围盒内");

        // BoxMarqueeOverlay union covers full physical area including negative Y, and hint
        // host maps inside the target monitor's visible work area (never clipped above Y=0).
        var union = BoxMarqueeOverlay.ComputePhysicalUnion(monitors);
        Check(union == new PixelRect(0, -50, 4480, 1440),
            $"物理虚拟屏并集应包含副屏负 Y 与完整右边界，实际 {union}");
        var primaryHintSlot = BoxMarqueeOverlay.ComputeHintHostRect(union!.Value, monitors[0], overlayScale: 1.5d);
        Check(primaryHintSlot is { } slot && Math.Abs(slot.Top - (50d / 1.5d)) < 0.01 && Math.Abs(slot.Left) < 0.01,
            $"负 Y 错位双屏下主屏提示条应下移至主屏可见工作区内，实际 {primaryHintSlot}");

        // TodoWidgetWindow toggle on secondary monitor with negative Y and 150% DPI.
        var secondaryWork = new PixelRect(2560, -75, 5120, 1465);
        var currentListPx = new PixelRect(4700, 1100, 5100, 1450);
        var weeklyPx = TodoWidgetWindow.ComputeToggledMonitorPixelBounds(
            currentListPx, targetWidthDip: 640, targetHeightDip: 520, secondaryWork, scale: 1.5d, savedAnchorPx: null);
        Check(weeklyPx.Left >= secondaryWork.Left && weeklyPx.Right <= secondaryWork.Right
            && weeklyPx.Top >= secondaryWork.Top && weeklyPx.Bottom <= secondaryWork.Bottom,
            $"副屏切周视图目标矩形必须完整留在目标屏工作区内，实际 {weeklyPx}");

        var restoredListPx = TodoWidgetWindow.ComputeToggledMonitorPixelBounds(
            weeklyPx, targetWidthDip: 286, targetHeightDip: 336, secondaryWork, scale: 1.5d, savedAnchorPx: (4700, -60));
        Check(restoredListPx.Top == -60 && restoredListPx.Left >= secondaryWork.Left,
            $"副屏负 Y 锚点切回列表时应精确恢复原物理位置，实际 {restoredListPx}");
    }

    private static void TestBoxMarqueePhysicalPlacement(
        Action pump,
        Action<Func<bool>, string> pumpUntil)
    {
        var monitors = MonitorCatalog.GetAll();
        var target = monitors.FirstOrDefault(m => !m.IsPrimary && m.WorkingArea.HasArea)
            ?? monitors.FirstOrDefault(m => m.WorkingArea.HasArea);
        if (target is null)
        {
            return;
        }

        var temp = Path.Combine(Path.GetTempPath(), $"BingLan-marquee-phys-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        var coordinator = new WidgetCoordinator(interactiveQa: true, dataDirectory: temp);
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        var previousGridSnap = WidgetWindowBase.GridSnapEnabled;
        WidgetWindowBase.GridSnapEnabled = false;
        try
        {
            coordinator.Start();
            pumpUntil(
                () => Application.Current.Windows.OfType<WidgetWindowBase>().Any(w => w.IsLoaded),
                "物理框选回归测试启动后应至少打开一张卡片");
            var appState = (AppState)typeof(WidgetCoordinator).GetField("_state", Private)!.GetValue(coordinator)!;
            var boxesBefore = appState.FileBoxes.Count;

            typeof(WidgetCoordinator).GetMethod("StartMarqueeFileBox", Private)!.Invoke(coordinator, []);
            BoxMarqueeOverlay? overlay = null;
            pumpUntil(
                () => (overlay = Application.Current.Windows.OfType<BoxMarqueeOverlay>().SingleOrDefault()) != null,
                "物理框选回归测试遮罩应打开");

            var work = target.WorkingArea;
            var scale = target.Dpi > 0 ? target.Dpi / 96d : 1d;
            var startX = work.Left + Math.Min(60, Math.Max(10, work.Width / 8));
            var startY = work.Top + Math.Min(16, Math.Max(4, work.Height / 16));
            var widthPx = Math.Min((int)Math.Round(360d * scale), Math.Max((int)Math.Ceiling(226d * scale), work.Width - 80));
            var heightPx = Math.Min((int)Math.Round(280d * scale), Math.Max((int)Math.Ceiling(166d * scale), work.Height - 80));

            overlay!.BeginPhysicalMarquee(startX, startY);
            overlay.UpdatePhysicalMarquee(startX + widthPx, startY + heightPx);
            overlay.CompleteMarquee();
            pump();

            Check(appState.FileBoxes.Count == boxesBefore + 1, "物理坐标框选完成后应新建一个分组盒");
            var createdState = appState.FileBoxes[^1];
            var createdWindow = Application.Current.Windows.OfType<FileBoxWindow>()
                .LastOrDefault(w => w.State.Id == createdState.Id);
            Check(createdWindow is not null, "物理坐标框选后应打开对应分组盒窗口");
            var handle = new WindowInteropHelper(createdWindow!).Handle;
            Check(handle != 0, "新建分组盒应已创建窗口句柄");
            Check(DockNativeMethods.GetWindowRect(handle, out var actual),
                "新建分组盒应能读取真实物理矩形");
            Check(Math.Abs(actual.Left - startX) <= 2 && Math.Abs(actual.Top - startY) <= 2,
                $"物理框选新建分组盒应精确落在目标屏（含负坐标）物理起点 ({startX}, {startY})，实际 ({actual.Left}, {actual.Top})");
            Check(Math.Abs((actual.Right - actual.Left) - widthPx) <= 2
                && Math.Abs((actual.Bottom - actual.Top) - heightPx) <= 2,
                $"物理框选新建分组盒尺寸应匹配 ({widthPx}x{heightPx})，实际 ({actual.Right - actual.Left}x{actual.Bottom - actual.Top})");
        }
        finally
        {
            WidgetWindowBase.GridSnapEnabled = previousGridSnap;
            coordinator.Dispose();
            foreach (var window in Application.Current.Windows.OfType<WidgetWindowBase>().ToList())
            {
                window.CanClose = true;
                window.Close();
            }
            pump();
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static void TestWidgetCoordinatorDisposeStopsTimerAndDisposesServices(
        Action pump,
        Action<Func<bool>, string> pumpUntil)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"BingLan-dispose-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        var coordinator = new WidgetCoordinator(interactiveQa: true, dataDirectory: temp);
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        try
        {
            coordinator.Start();
            pumpUntil(
                () => Application.Current.Windows.OfType<WidgetWindowBase>().Any(window => window.IsLoaded),
                "启动后应打开至少一张卡片");

            typeof(WidgetCoordinator).GetMethod("ScheduleSave", Private)!.Invoke(coordinator, []);
            var saveTimer = (DispatcherTimer)typeof(WidgetCoordinator).GetField("_saveTimer", Private)!.GetValue(coordinator)!;
            Check(saveTimer.IsEnabled, "调用 ScheduleSave 后保存定时器应处于运行态");

            coordinator.Dispose();

            Check(!saveTimer.IsEnabled, "WidgetCoordinator.Dispose() 必须停止 _saveTimer");
            var peek = typeof(WidgetCoordinator).GetField("_peek", Private)!.GetValue(coordinator)!;
            var peekDisposed = (bool)peek.GetType().GetField("_disposed", Private)!.GetValue(peek)!;
            Check(peekDisposed, "WidgetCoordinator.Dispose() 必须释放 _peek");
        }
        finally
        {
            foreach (var window in Application.Current.Windows.OfType<WidgetWindowBase>().ToList())
            {
                window.CanClose = true;
                window.Close();
            }
            pump();
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static void TestUiDiagnosticsUntrackedDescription()
    {
        var untracked = UiDiagnostics.FormatDescription(
            operation: null,
            hooksAttached: false,
            lastActivity: (int)UiActivity.DesktopEvent,
            currentStarted: 0,
            now: 1000);
        Check(untracked.Contains("未启用调度追踪", StringComparison.Ordinal)
            && !untracked.Contains("不在调度任务中", StringComparison.Ordinal),
            $"未启用调度钩子时应明确提示「未启用调度追踪」，实际：{untracked}");

        var tracked = UiDiagnostics.FormatDescription(
            operation: null,
            hooksAttached: true,
            lastActivity: -1,
            currentStarted: 0,
            now: 1000);
        Check(tracked.Contains("不在调度任务中", StringComparison.Ordinal),
            $"启用调度钩子且当前无活动任务时应提示「不在调度任务中」，实际：{tracked}");
    }

    private static void TestUiDiagnosticsKeepsSystemEventsHealthy(
        Action pump,
        Action<Func<bool>, string> pumpUntil)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"BingLan-uidiag-sysevents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        EventHandler dummyDisplayHandler = static (_, _) => { };
        try
        {
            // Start diagnostics before subscribing to DisplaySettingsChanged (mirroring
            // WidgetCoordinator's constructor order) and confirm SystemEvents' hidden
            // broadcast window remains responsive on a live message loop.
            UiDiagnostics.Start(Dispatcher.CurrentDispatcher, temp, trackOperations: false);
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += dummyDisplayHandler;

            var invoked = 0;
            Microsoft.Win32.SystemEvents.InvokeOnEventsThread((Action)(() => Interlocked.Exchange(ref invoked, 1)));
            pumpUntil(() => Volatile.Read(ref invoked) == 1,
                "UiDiagnostics.Start 后进程级 SystemEvents 消息泵必须保持健康并能正常分发回调");
            pump();
        }
        finally
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= dummyDisplayHandler;
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static void TestInteractiveQaCleanDesktopIsolation(Action pump)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"BingLan-cleandesktop-qa-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var checkpointPath = WidgetCoordinator.CleanDesktopCheckpointPath(temp);
            var adapter = new CleanDesktopAdapter(checkpointPath, disableShellMutations: true);
            Check(adapter.IsShellMutationDisabled, "启用 disableShellMutations 时只读隔离属性必须为 true");

            var resume = adapter.ResumeOrEnableAsync().GetAwaiter().GetResult();
            Check(resume.Succeeded && resume.RestoredWhenFailed && resume.OriginalStateKnown && resume.Problem.Length == 0
                && adapter.IsActive,
                "QA 隔离模式下 ResumeOrEnableAsync 应直接成功返回且不创建检查点");
            Check(!File.Exists(checkpointPath), "QA 隔离模式严禁写入桌面图标检查点文件");

            var enableErr = adapter.EnableAsync().GetAwaiter().GetResult();
            Check(enableErr.Length == 0 && adapter.IsActive && !File.Exists(checkpointPath),
                "QA 隔离模式下 EnableAsync 不得写入检查点或调用 Shell");

            var hiddenNow = adapter.AreIconsHiddenNowAsync().GetAwaiter().GetResult();
            Check(!hiddenNow, "QA 隔离模式下 AreIconsHiddenNowAsync 应安全返回 false");

            var restoredFromSettings = adapter.RestoreIconsFromSettingsAsync().GetAwaiter().GetResult();
            Check(restoredFromSettings, "QA 隔离模式下 RestoreIconsFromSettingsAsync 应安全返回 true");

            var disabled = adapter.DisableAsync().GetAwaiter().GetResult();
            Check(disabled && !adapter.IsActive, "QA 隔离模式下 DisableAsync 应安全返回 true 并清除激活状态");

            adapter.Dispose();
            Check(!File.Exists(checkpointPath), "QA 隔离模式下 Dispose 不得写删检查点或恢复真实桌面图标");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }

        var coordinatorDir = Path.Combine(Path.GetTempPath(), $"BingLan-qa-coord-{Guid.NewGuid():N}");
        Directory.CreateDirectory(coordinatorDir);
        var sentinelCheckpoint = WidgetCoordinator.CleanDesktopCheckpointPath(coordinatorDir);
        const string sentinelContent = "sentinel-qa-do-not-touch";
        File.WriteAllText(sentinelCheckpoint, sentinelContent);
        new BingLan.Core.Services.LocalStateStore(coordinatorDir).Save(new AppState { CleanDesktopEnabled = true });
        var coordinator = new WidgetCoordinator(interactiveQa: true, dataDirectory: coordinatorDir);
        try
        {
            coordinator.Start();
            pump();
            Check(File.Exists(sentinelCheckpoint) && File.ReadAllText(sentinelCheckpoint) == sentinelContent,
                "interactive-QA WidgetCoordinator 不得触碰或清除预置桌面图标检查点");
            var cleanDesktop = (CleanDesktopAdapter)typeof(WidgetCoordinator)
                .GetField("_cleanDesktop", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(coordinator)!;
            Check(cleanDesktop.IsShellMutationDisabled,
                "interactive-QA WidgetCoordinator 的 _cleanDesktop 必须启用 Shell 变更隔离");
        }
        finally
        {
            coordinator.Dispose();
            foreach (var window in Application.Current.Windows.OfType<WidgetWindowBase>().ToList())
            {
                window.CanClose = true;
                window.Close();
            }
            pump();
            try { Directory.Delete(coordinatorDir, true); } catch (IOException) { }
        }
    }

    private static void TestTaskbarAdapterDisposeSerializesInFlightAutoHideWrite(
        Action pump,
        Action<Func<bool>, string> pumpUntil)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"BingLan-tb-dispose-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            // Case 1: Dispose runs while SetAutoHide(true) is in flight on a worker thread.
            var cp1 = Path.Combine(temp, "case1.json");
            var autoHideState = false;
            var setCalls = new List<bool>();
            var enterSetTrue = new ManualResetEventSlim(false);
            var releaseSetTrue = new ManualResetEventSlim(false);
            var ops1 = new TaskbarPlatformOps
            {
                GetAutoHide = () => Volatile.Read(ref autoHideState),
                SetAutoHide = value =>
                {
                    if (value)
                    {
                        enterSetTrue.Set();
                        releaseSetTrue.Wait(TimeSpan.FromSeconds(5));
                    }
                    lock (setCalls) { setCalls.Add(value); }
                    Volatile.Write(ref autoHideState, value);
                    return true;
                },
                HasTaskbarWindow = () => true,
                ReadTaskbarIdentity = () => (100, 200),
                IsSystemTransparencyEnabled = () => true,
                TryWriteSystemTransparency = _ => true,
                ReadEnvironment = _ => new BingLan.Core.Taskbar.TaskbarEnvironment(26200, false, false, true, null),
                FindTaskbars = () => [100],
                TrySetAccent = (IReadOnlyList<nint> _, int _, out string error) => { error = string.Empty; return true; }
            };

            var adapter1 = new TaskbarAdapter(cp1, ops: ops1);
            var applyTask1 = adapter1.ApplyAsync(TaskbarMode.SmartHide);
            pumpUntil(() => enterSetTrue.IsSet, "Case1: SetAutoHide(true) 已进入后台写入");

            _ = Task.Run(() =>
            {
                Thread.Sleep(50);
                releaseSetTrue.Set();
            });
            adapter1.Dispose();
            pumpUntil(() => applyTask1.IsCompleted, "Case1: ApplyAsync 随 Dispose 收尾完成");
            lock (setCalls)
            {
                Check(setCalls.SequenceEqual([true, false]),
                    $"Case1: Dispose 必须等待在途写入结束再恢复（实际调用={string.Join(",", setCalls)}）");
            }
            Check(!Volatile.Read(ref autoHideState) && !File.Exists(cp1),
                "Case1: Dispose 返回后任务栏不得滞留自动隐藏且检查点必须已删除");

            // Case 2: Dispose wins the lock before queued SetAutoHide(true) runs.
            var cp2 = Path.Combine(temp, "case2.json");
            var autoHideState2 = false;
            var setCalls2 = new List<bool>();
            var enterGet = new ManualResetEventSlim(false);
            var releaseGet = new ManualResetEventSlim(false);
            var ops2 = new TaskbarPlatformOps
            {
                GetAutoHide = () =>
                {
                    enterGet.Set();
                    releaseGet.Wait(TimeSpan.FromSeconds(5));
                    return Volatile.Read(ref autoHideState2);
                },
                SetAutoHide = value =>
                {
                    lock (setCalls2) { setCalls2.Add(value); }
                    Volatile.Write(ref autoHideState2, value);
                    return true;
                },
                HasTaskbarWindow = () => true,
                ReadTaskbarIdentity = () => (100, 200),
                IsSystemTransparencyEnabled = () => true,
                TryWriteSystemTransparency = _ => true,
                ReadEnvironment = _ => new BingLan.Core.Taskbar.TaskbarEnvironment(26200, false, false, true, null),
                FindTaskbars = () => [100],
                TrySetAccent = (IReadOnlyList<nint> _, int _, out string error) => { error = string.Empty; return true; }
            };

            var adapter2 = new TaskbarAdapter(cp2, ops: ops2);
            var applyTask2 = adapter2.ApplyAsync(TaskbarMode.SmartHide);
            pumpUntil(() => enterGet.IsSet, "Case2: ApplyAutoHide 初始 GetAutoHide 已开始");
            adapter2.Dispose();
            releaseGet.Set();
            pumpUntil(() => applyTask2.IsCompleted, "Case2: ApplyAsync 取消并结束");
            pump();
            lock (setCalls2)
            {
                Check(setCalls2.Count == 0,
                    $"Case2: Dispose 之后排队的后台任务严禁再写入 SetAutoHide(true)（实际调用={setCalls2.Count}）");
            }
            Check(!Volatile.Read(ref autoHideState2) && !File.Exists(cp2),
                "Case2: 未写入系统状态且无残留检查点");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static void TestTaskbarAdapterReconcileSerializesWithSystemDefaultSwitch(
        Action pump,
        Action<Func<bool>, string> pumpUntil)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"BingLan-tb-reconcile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        var cp = Path.Combine(temp, "reconcile.json");
        var autoHideState = false;
        var setTrueDuringReconcile = 0;
        var blockNextGet = false;
        var enterReconcileGet = new ManualResetEventSlim(false);
        var releaseReconcileGet = new ManualResetEventSlim(false);

        var ops = new TaskbarPlatformOps
        {
            GetAutoHide = () =>
            {
                if (blockNextGet)
                {
                    blockNextGet = false;
                    enterReconcileGet.Set();
                    releaseReconcileGet.Wait(TimeSpan.FromSeconds(5));
                    return false;
                }
                return Volatile.Read(ref autoHideState);
            },
            SetAutoHide = value =>
            {
                if (value)
                {
                    Interlocked.Increment(ref setTrueDuringReconcile);
                }
                Volatile.Write(ref autoHideState, value);
                return true;
            },
            HasTaskbarWindow = () => true,
            ReadTaskbarIdentity = () => (300, 400),
            IsSystemTransparencyEnabled = () => true,
            TryWriteSystemTransparency = _ => true,
            ReadEnvironment = _ => new BingLan.Core.Taskbar.TaskbarEnvironment(26200, false, false, true, null),
            FindTaskbars = () => [300],
            TrySetAccent = (IReadOnlyList<nint> _, int _, out string error) => { error = string.Empty; return true; }
        };

        using var adapter = new TaskbarAdapter(cp, ops: ops);
        try
        {
            var enableTask = adapter.ApplyAsync(TaskbarMode.SmartHide);
            pumpUntil(() => enableTask.IsCompleted, "初始开启 SmartHide 完成");
            Check(Volatile.Read(ref autoHideState) && File.Exists(cp), "SmartHide 已启用且写入检查点");

            // Reset counter and simulate Explorer restart reconcile racing with ApplyAsync(SystemDefault).
            Interlocked.Exchange(ref setTrueDuringReconcile, 0);
            Volatile.Write(ref autoHideState, false);
            blockNextGet = true;

            var reconcileTask = adapter.ReconcileAutoHideForTestsAsync();
            pumpUntil(() => enterReconcileGet.IsSet, "ReconcileAutoHideAsync 已进入后台检查");

            var disableTask = adapter.ApplyAsync(TaskbarMode.SystemDefault);
            releaseReconcileGet.Set();
            pumpUntil(() => reconcileTask.IsCompleted && disableTask.IsCompleted, "恢复与切回默认均已完成");
            pump();

            Check(Volatile.Read(ref setTrueDuringReconcile) == 0,
                $"切回系统默认后 Reconcile 写入前版本校验必须拦截 SetAutoHide(true)（实际={setTrueDuringReconcile}）");
            Check(!Volatile.Read(ref autoHideState) && !File.Exists(cp) && adapter.ActiveMode == TaskbarMode.SystemDefault,
                "切回系统默认后任务栏保持非自动隐藏且检查点清理干净");
        }
        finally
        {
            adapter.Dispose();
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static void TestTaskbarAdapterCompetitorTakeoverKeepsCheckpointUntilRollbackSucceeds(
        Action pump,
        Action<Func<bool>, string> pumpUntil)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"BingLan-tb-competitor-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        var cp = Path.Combine(temp, "competitor.json");
        var systemTransparency = false;
        string? customizer = null;
        var rollbackSuccess = false;
        var blockFalseWrite = false;
        var enterRollback = new ManualResetEventSlim(false);
        var releaseRollback = new ManualResetEventSlim(false);
        var accentDisabledCalls = 0;

        var ops = new TaskbarPlatformOps
        {
            GetAutoHide = () => false,
            SetAutoHide = _ => true,
            HasTaskbarWindow = () => true,
            ReadTaskbarIdentity = () => (100, 200),
            IsSystemTransparencyEnabled = () => Volatile.Read(ref systemTransparency),
            TryWriteSystemTransparency = enabled =>
            {
                if (!enabled && blockFalseWrite)
                {
                    enterRollback.Set();
                    releaseRollback.Wait(TimeSpan.FromSeconds(5));
                    if (!rollbackSuccess)
                    {
                        return false;
                    }
                }
                Volatile.Write(ref systemTransparency, enabled);
                return true;
            },
            ReadEnvironment = look => new BingLan.Core.Taskbar.TaskbarEnvironment(
                22000,
                false,
                false,
                Volatile.Read(ref systemTransparency),
                look ? customizer : null),
            FindTaskbars = () => [500],
            TrySetAccent = (IReadOnlyList<nint> _, int state, out string error) =>
            {
                if (state == TaskbarNativeMethods.AccentDisabled)
                {
                    Interlocked.Increment(ref accentDisabledCalls);
                }
                error = string.Empty;
                return true;
            }
        };

        try
        {
            // ApplyAsync(Blur) via WindowsBuild 19045 uses Win32 accent & sets OriginalSystemTransparency=false.
            var opsWin10 = new TaskbarPlatformOps
            {
                GetAutoHide = ops.GetAutoHide,
                SetAutoHide = ops.SetAutoHide,
                HasTaskbarWindow = ops.HasTaskbarWindow,
                ReadTaskbarIdentity = ops.ReadTaskbarIdentity,
                IsSystemTransparencyEnabled = ops.IsSystemTransparencyEnabled,
                TryWriteSystemTransparency = ops.TryWriteSystemTransparency,
                ReadEnvironment = look => new BingLan.Core.Taskbar.TaskbarEnvironment(
                    19045,
                    false,
                    false,
                    Volatile.Read(ref systemTransparency),
                    look ? customizer : null),
                FindTaskbars = ops.FindTaskbars,
                TrySetAccent = ops.TrySetAccent
            };
            using var adapterWin10 = new TaskbarAdapter(cp, ops: opsWin10);
            var blurTask = adapterWin10.ApplyAsync(TaskbarMode.Blur);
            pumpUntil(() => blurTask.IsCompleted, "Blur 模式应用完成");
            Check(Volatile.Read(ref systemTransparency) && File.Exists(cp),
                "初始 Blur 模式开启系统透明并落盘检查点");

            Interlocked.Exchange(ref accentDisabledCalls, 0);
            customizer = "TranslucentTB";
            blockFalseWrite = true;
            rollbackSuccess = false;

            adapterWin10.RunKeepAliveForTests(forceTickCount: 9);
            pumpUntil(() => enterRollback.IsSet, "竞品接管已发起后台系统透明回滚");

            // While rollback is still in flight: checkpoint stays on disk with TransparencyApplied=false.
            Check(File.Exists(cp), "回滚在途时检查点不得被提前删除");
            var midCp = BingLan.Core.Taskbar.TaskbarCheckpoint.Parse(File.ReadAllText(cp));
            Check(midCp is { TransparencyApplied: false, OriginalSystemTransparency: false },
                "回滚在途检查点必须清除 TransparencyApplied 并保留 OriginalSystemTransparency=false");

            // Release rollback with failure: checkpoint must still stay so next run retries.
            releaseRollback.Set();
            pumpUntil(() => adapterWin10.WaitForPendingRollbackForTests().IsCompleted, "失败回滚任务结束");
            Check(File.Exists(cp) && Volatile.Read(ref systemTransparency),
                "系统透明回滚失败时必须保留检查点以便下次启动重试");
            Check(Volatile.Read(ref accentDisabledCalls) == 0,
                "竞品接管让步期间不得重置竞品的任务栏 Accent");

            // Now confirm recovery succeeds when system transparency rollback works.
            blockFalseWrite = false;
            var recovered = TaskbarAdapter.RecoverFromCheckpoint(cp, opsWin10);
            Check(recovered && !Volatile.Read(ref systemTransparency) && !File.Exists(cp),
                "回滚确认成功后清除系统透明并删除检查点");
            Check(Volatile.Read(ref accentDisabledCalls) == 0,
                "仅恢复系统透明的检查点不得调用 TrySetAccent(AccentDisabled)");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static void TestBackgroundWinEventPumpRetiringThreadDoesNotConsumeNewThreadQueue()
    {
        using var pump = new BackgroundWinEventPump(TimeSpan.FromMilliseconds(50));
        var sub1 = pump.Subscribe(
            DockNativeMethods.EventSystemForeground,
            DockNativeMethods.EventSystemForeground,
            static m => m.ChildId == 0,
            static _ => { });
        Check(sub1.IsActive, "首个订阅应成功激活");
        var firstTid = pump.CurrentThreadManagedIdForTests;
        Check(firstTid is > 0, "首个泵线程应已运行");

        var releaseOldThread = new ManualResetEventSlim(false);
        pump.BlockCurrentPumpForTests(releaseOldThread);

        // Trigger Unsubscribe + StopThreadLocked(50ms timeout) while old thread stays blocked past CommandTimeout.
        _ = Task.Run(() =>
        {
            Thread.Sleep(2400);
            releaseOldThread.Set();
        });
        sub1.Dispose();

        // Immediately subscribe on a fresh successor pump thread while the old thread is still retiring.
        var sub2 = pump.Subscribe(
            DockNativeMethods.EventSystemForeground,
            DockNativeMethods.EventSystemForeground,
            static m => m.ChildId == 0,
            static _ => { });
        try
        {
            var secondTid = pump.CurrentThreadManagedIdForTests;
            Check(sub2.IsActive && pump.IsRunning && pump.ActiveHookCount == 1,
                "旧线程超时退役期间的新订阅必须成功落到新线程并激活");
            Check(secondTid is > 0 && secondTid != firstTid,
                $"新订阅应运行在独立新线程（old={firstTid}, new={secondTid}）");

            // Wait for old retiring thread to finish its finally block, then verify sub2 survives intact.
            Check(releaseOldThread.Wait(TimeSpan.FromSeconds(5)), "旧线程释放门应在超时内触发");
            Thread.Sleep(150);
            Check(sub2.IsActive && pump.IsRunning && pump.ActiveHookCount == 1,
                "退役旧线程退出收尾后不得影响新线程队列或卸载新订阅");
        }
        finally
        {
            releaseOldThread.Set();
            sub2.Dispose();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}

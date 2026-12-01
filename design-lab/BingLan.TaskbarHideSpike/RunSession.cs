using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BingLan.TaskbarHideSpike;

internal sealed class RunSession(int seconds, bool noGuard, Action<string> log)
{
    private const int FallbackMs = 500;
    private readonly Guid _id = Guid.NewGuid();
    private readonly TaskbarOps _ops = new(log);
    private readonly Queue<(uint Type, nint Window, uint Time)> _events = new();
    private readonly List<nint> _globalHooks = [];
    private readonly List<nint> _explorerHooks = [];
    private readonly Dictionary<long, Bar> _observed = [];
    private readonly HashSet<ExplorerIdentity> _initialized = [];
    private ForegroundWindow _foreground;
    private long _foregroundAt;
    private long? _minimizeAt;
    private long _deadline;
    private long _nextProbe;
    private long _nextFocusCheck = long.MaxValue;
    private long _explorerReadyAt;
    private ExplorerIdentity _explorer;
    private bool _showingForPanel;
    private bool _initial = true;
    private EventWaitHandle _stop = null!;
    private Native.WinEventProc _onEvent = null!;

    internal int Execute()
    {
        using var mutex = Recovery.OpenMutex();
        if (!Recovery.Acquire(mutex, 0))
        {
            log("run refused: another experiment or recovery owns this session");
            return 3;
        }

        try
        {
            return ExecuteLocked();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private int ExecuteLocked()
    {
        if (File.Exists(Recovery.StatePath))
        {
            log($"run refused: an unrecovered journal exists at {Recovery.StatePath}");
            log(Recovery.ManualHelp);
            return 3;
        }

        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, Recovery.StopName(_id));
        _stop = stop;
        var finished = new ManualResetEventSlim();
        Native.ConsoleHandler onConsole = type =>
        {
            if (type is not (0 or 1 or 2 or 5 or 6))
                return false;
            stop.Set();
            if (type is 2 or 5 or 6)
                finished.Wait(4000);
            return true;
        };
        UnhandledExceptionEventHandler onUnhandled = (_, _) =>
        {
            stop.Set();
            finished.Wait(4000);
        };
        if (!Native.SetConsoleCtrlHandler(onConsole, true))
        {
            log($"API failure SetConsoleCtrlHandler error={Marshal.GetLastPInvokeError()}");
            return 3;
        }
        AppDomain.CurrentDomain.UnhandledException += onUnhandled;

        var result = 0;
        var saved = false;
        try
        {
            var desktop = _ops.ReadDesktop();
            if (desktop.Primary is not { } primary)
            {
                log("run refused: no primary Explorer taskbar in this desktop");
                return 3;
            }

            var appBar = TaskbarOps.ReadAppBar(primary);
            if (appBar is < 0 or > 3)
            {
                log($"run refused: unsupported ABM_GETSTATE value 0x{appBar:X}");
                return 3;
            }
            using var self = Process.GetCurrentProcess();
            _deadline = Environment.TickCount64 + seconds * 1000L;
            var state = SavedState.Capture(_id, self.Id, self.StartTime.ToUniversalTime().Ticks,
                _deadline + 10_000, desktop, appBar);
            Recovery.Save(state);
            saved = true;
            log($"run start id={_id:N} seconds={seconds} explorer={desktop.Explorer.Pid} appbar=0x{appBar:X} guard={!noGuard}");
            if (!noGuard && !Recovery.StartGuard(_id))
            {
                log("run refused: recovery process did not confirm readiness");
                // Explorer has not been changed. Leave the journal if deletion fails.
                File.Delete(Recovery.StatePath);
                saved = false;
                return 3;
            }

            _onEvent = OnWinEvent;
            AddHook(_globalHooks, Native.Foreground, Native.Foreground, 0);
            AddHook(_globalHooks, Native.MinimizeStart, Native.MinimizeStart, 0);
            _ = Native.PeekMessage(out _, 0, 0, 0, 0); // Create the thread's message queue.
            RunLoop();
        }
        catch (Exception ex)
        {
            log($"run error: {ex.Message}");
            result = 1;
        }
        finally
        {
            try
            {
                stop.Set();
                RemoveHooks(_explorerHooks);
                RemoveHooks(_globalHooks);
            }
            finally
            {
                try
                {
                    if (saved)
                    {
                        try
                        {
                            if (Recovery.RestoreLocked(_id, false, log) != 0)
                                result = 4;
                        }
                        catch (Exception ex)
                        {
                            result = Recovery.Failed(log, ex.Message);
                        }
                    }
                }
                finally
                {
                    finished.Set();
                    AppDomain.CurrentDomain.UnhandledException -= onUnhandled;
                    Native.SetConsoleCtrlHandler(onConsole, false);
                    GC.KeepAlive(onConsole);
                    GC.KeepAlive(_onEvent);
                }
            }
        }
        return result;
    }

    private bool Active() => !_stop.WaitOne(0) && Environment.TickCount64 < _deadline;

    private void RunLoop()
    {
        nint[] handles = [_stop.SafeWaitHandle.DangerousGetHandle()];
        while (Active())
        {
            var now = Environment.TickCount64;
            var wakeAt = Math.Min(_deadline, Math.Min(_nextProbe, _nextFocusCheck));
            const uint allInput = 0x04FF, inputAvailable = 0x0004;
            var signal = Native.MsgWaitForMultipleObjectsEx(1, handles,
                (uint)Math.Max(0, wakeAt - now), allInput, inputAvailable);
            if (signal == Native.WaitFailed)
                throw new InvalidOperationException($"MsgWaitForMultipleObjectsEx failed, error={Marshal.GetLastPInvokeError()}");
            if (signal == 0)
                break;

            // Bound each drain so a flood of shell events cannot starve the deadline.
            for (var i = 0; i < 128 && Native.PeekMessage(out var message, 0, 0, 0, 1); i++)
            {
                if (message.Id == Native.Quit)
                    return;
                Native.DispatchMessage(ref message);
            }
            if (!Active())
                break;

            var reason = DrainEvents();
            now = Environment.TickCount64;
            if (reason is not null || now >= _nextProbe || now >= _nextFocusCheck)
            {
                var periodic = now >= _nextProbe;
                if (periodic)
                    _nextProbe = now + FallbackMs;
                Reconcile(reason ?? (periodic ? "fallback" : "foreground-settled"));
            }
        }
        log(Environment.TickCount64 >= _deadline ? "run duration elapsed" : "run stop requested");
    }

    private void OnWinEvent(nint hook, uint type, nint window, int obj, int child, uint thread, uint time)
    {
        if (_events.Count < 4096 && obj == 0 && child == 0 && window != 0)
            _events.Enqueue((type, window, time));
    }

    private string? DrainEvents()
    {
        string? reason = null;
        while (_events.TryDequeue(out var item))
        {
            switch (item.Type)
            {
                case Native.MinimizeStart:
                    // WinEvent time is a wrapping, 32-bit system uptime in milliseconds.
                    _minimizeAt = Environment.TickCount64 - unchecked((uint)Environment.TickCount - item.Time);
                    var minimized = TaskbarOps.Identify(item.Window);
                    log($"minimize-start class={minimized.Class} process={minimized.Process} event_tick={item.Time}");
                    reason = "minimize-start";
                    break;
                case Native.Foreground:
                    ObserveForeground(TaskbarOps.Identify(item.Window));
                    reason ??= "foreground";
                    break;
                case Native.ObjectShow:
                case Native.ObjectHide:
                case Native.LocationChange:
                    if (HideRules.IsTaskbar(TaskbarOps.ClassOf(item.Window)))
                    {
                        if (item.Type != Native.LocationChange)
                            log($"taskbar-event hwnd=0x{item.Window:X} type={(item.Type == Native.ObjectShow ? "show" : "hide")} event_tick={item.Time}");
                        reason ??= "taskbar-event";
                    }
                    break;
            }
        }
        return reason;
    }

    private void ObserveForeground(ForegroundWindow foreground)
    {
        if (foreground == _foreground)
            return;
        _foreground = foreground;
        _foregroundAt = Environment.TickCount64;
        log($"foreground hwnd=0x{foreground.Handle:X} class={foreground.Class} process={foreground.Process} kind={foreground.Kind}");
    }

    private void Reconcile(string cause)
    {
        var desktop = _ops.ReadDesktop();
        ObserveForeground(TaskbarOps.Identify(Native.GetForegroundWindow()));
        var now = Environment.TickCount64;
        _nextFocusCheck = long.MaxValue;

        if (_explorer != desktop.Explorer)
        {
            log($"explorer changed old={_explorer.Pid} new={desktop.Explorer.Pid}");
            RemoveHooks(_explorerHooks);
            _explorer = desktop.Explorer;
            _explorerReadyAt = _initial ? now : now + 1000;
            if (_explorer.Pid != 0)
            {
                AddHook(_explorerHooks, Native.ObjectShow, Native.ObjectHide, _explorer.Pid);
                AddHook(_explorerHooks, Native.LocationChange, Native.LocationChange, _explorer.Pid);
            }
        }

        ObserveBars(desktop);
        if (!Active() || now < _explorerReadyAt || desktop.Primary is not { } primary)
            return;

        if (_initialized.Add(desktop.Explorer))
        {
            var flags = TaskbarOps.ReadAppBar(primary);
            if ((flags & Native.AutoHide) == 0 && Active())
                _ops.SetAppBar(primary, flags | Native.AutoHide, Active);
            ObserveForeground(TaskbarOps.Identify(Native.GetForegroundWindow()));
            now = Environment.TickCount64;
        }

        var ended = _showingForPanel && HideRules.PanelSessionEnded(_foreground.Kind, now - _foregroundAt,
            TaskbarOps.PointerOver(desktop.Bars));
        var session = _showingForPanel && !ended;
        if (session && _foreground.Kind == ForegroundKind.Taskbar && now < _foregroundAt + 600)
            _nextFocusCheck = _foregroundAt + 600;
        var mode = HideRules.Decide(_foreground.Kind, session);
        var show = mode == BarMode.Show || (mode == BarMode.Keep && session);
        if (!show && _foreground.Kind == ForegroundKind.Taskbar
            && HideRules.ShouldReleaseFocus(_initial, ended, now - _minimizeAt, TaskbarOps.ModifierHeld()))
        {
            if (Active())
                _ops.ReleaseFocus(_foreground.Handle);
            // A panel may have taken foreground while the focus request was in flight.
            ObserveForeground(TaskbarOps.Identify(Native.GetForegroundWindow()));
            show = HideRules.Decide(_foreground.Kind, session) == BarMode.Show;
        }
        var reason = _initial ? "initial" : $"{cause}/{_foreground.Kind}";
        _initial = false;
        _showingForPanel = show;
        foreach (var bar in desktop.Bars)
            _ops.Apply(bar, show, show, reason, Active);
    }

    private void ObserveBars(DesktopSnapshot desktop)
    {
        var present = desktop.Bars.Select(bar => bar.Handle).ToHashSet();
        foreach (var gone in _observed.Keys.Where(handle => !present.Contains(handle)).ToArray())
        {
            log($"taskbar removed hwnd=0x{gone:X}");
            _observed.Remove(gone);
        }
        foreach (var bar in desktop.Bars)
        {
            if (!_observed.TryGetValue(bar.Handle, out var previous) || previous.Visible != bar.Visible
                || previous.Enabled != bar.Enabled || previous.VisibleHeight != bar.VisibleHeight
                || previous.Monitor != bar.Monitor || previous.Pid != bar.Pid)
                log($"taskbar {bar.Description}");
            _observed[bar.Handle] = bar;
        }
    }

    private void AddHook(List<nint> hooks, uint min, uint max, uint pid)
    {
        const uint outOfContextSkipOwnProcess = 2;
        var hook = Native.SetWinEventHook(min, max, 0, _onEvent, pid, 0, outOfContextSkipOwnProcess);
        if (hook == 0)
            log($"API failure SetWinEventHook events=0x{min:X}-0x{max:X} pid={pid} error={Marshal.GetLastPInvokeError()}");
        else
            hooks.Add(hook);
    }

    private void RemoveHooks(List<nint> hooks)
    {
        foreach (var hook in hooks)
        {
            if (!Native.UnhookWinEvent(hook))
                log($"API failure UnhookWinEvent error={Marshal.GetLastPInvokeError()}");
        }
        hooks.Clear();
    }
}

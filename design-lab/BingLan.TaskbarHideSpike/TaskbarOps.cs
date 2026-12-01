using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BingLan.TaskbarHideSpike;

internal readonly record struct ExplorerIdentity(uint Pid, long StartedUtcTicks);
internal readonly record struct ForegroundWindow(nint Handle, string Class, string Process)
{
    internal ForegroundKind Kind => HideRules.Classify(Class, Process);
}

internal sealed record Bar(long Handle, string Class, uint Pid, string Process, bool Visible, bool Enabled,
    Rect? Bounds, Rect? Monitor, int? VisibleHeight)
{
    internal nint Window => (nint)Handle;
    internal string Description =>
        $"hwnd=0x{Handle:X} class={Class} process={Process} pid={Pid} visible={Visible} enabled={Enabled} " +
        $"rect={Bounds?.ToString() ?? "unknown"} monitor={Monitor?.ToString() ?? "unknown"} height_px={VisibleHeight?.ToString() ?? "unknown"}";
}

internal sealed record DesktopSnapshot(ExplorerIdentity Explorer, Bar[] Bars)
{
    internal Bar? Primary => Bars.FirstOrDefault(bar => bar.Class == "Shell_TrayWnd" && bar.Pid == Explorer.Pid);
}

internal sealed class TaskbarOps(Action<string> log)
{
    private readonly Dictionary<nint, (ForegroundWindow Window, uint Pid)> _known = [];
    private ExplorerIdentity _lastExplorer;
    private bool _lookupWasEmpty;

    internal DesktopSnapshot ReadDesktop()
    {
        var windows = ReadWindows();
        var anchor = windows.FirstOrDefault(window => window.Class == "Shell_TrayWnd" && window.Process == "explorer");
        if (anchor.Handle == 0)
            anchor = windows.FirstOrDefault(window => window.Process == "explorer");
        if (anchor.Handle == 0)
            return Empty("no taskbar window");

        var pid = PidOf(anchor.Handle);
        // Process queries can fail while a shell panel is up; the same pid keeps its identity.
        var explorer = pid == _lastExplorer.Pid ? _lastExplorer : new ExplorerIdentity(pid, ProcessStart(pid));
        if (explorer.StartedUtcTicks == 0)
            return Empty($"no start time for pid {pid}");
        _lastExplorer = explorer;
        _lookupWasEmpty = false;

        var monitors = new List<Rect>();
        if (!Native.EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            if (MonitorBounds(monitor) is { } bounds)
                monitors.Add(bounds);
            return true;
        }, 0))
            log("API failure EnumDisplayMonitors");

        var bars = windows.Where(window => PidOf(window.Handle) == pid)
            .Select(window => ReadBar(window, pid, monitors)).ToArray();
        return new(explorer, bars);
    }

    private DesktopSnapshot Empty(string why)
    {
        if (!_lookupWasEmpty)
            log($"taskbar lookup empty: {why}");
        _lookupWasEmpty = true;
        return new(default, []);
    }

    private ForegroundWindow[] ReadWindows()
    {
        var windows = new List<(nint Handle, string Class)>();
        if (!Native.EnumWindows((window, _) =>
        {
            var name = ClassOf(window);
            if (HideRules.IsTaskbar(name))
                windows.Add((window, name));
            return true;
        }, 0))
            log($"API failure EnumWindows error={Marshal.GetLastPInvokeError()}");

        // Enumeration misses the taskbars while Start, search or quick settings are up
        // (observed on build 26300), so also look them up directly and keep live handles.
        foreach (var name in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            for (nint window = Native.FindWindowExW(0, 0, name, null); window != 0;
                 window = Native.FindWindowExW(0, window, name, null))
            {
                if (!windows.Any(item => item.Handle == window))
                    windows.Add((window, name));
            }
        }

        foreach (var (handle, known) in _known.ToArray())
        {
            if (!Native.IsWindow(handle) || PidOf(handle) != known.Pid || ClassOf(handle) != known.Window.Class)
                _known.Remove(handle);
        }

        foreach (var window in windows)
        {
            var pid = PidOf(window.Handle);
            if (_known.TryGetValue(window.Handle, out var cached) && cached.Pid == pid)
                continue;
            var process = ProcessName(pid);
            if (process.Length != 0)
                _known[window.Handle] = (new ForegroundWindow(window.Handle, window.Class, process), pid);
        }

        return _known.Values.Select(item => item.Window).ToArray();
    }

    private Bar ReadBar(ForegroundWindow window, uint pid, List<Rect> monitors)
    {
        var visible = Native.IsWindowVisible(window.Handle);
        var enabled = Native.IsWindowEnabled(window.Handle);
        if (!Native.GetWindowRect(window.Handle, out var rect))
        {
            log($"API failure GetWindowRect hwnd=0x{window.Handle:X} error={Marshal.GetLastPInvokeError()}");
            return new(window.Handle, window.Class, pid, window.Process, visible, enabled, null, null, visible ? null : 0);
        }

        var nearest = MonitorBounds(Native.MonitorFromWindow(window.Handle, 2));
        Rect? monitor = nearest is { } bounds ? HideRules.BarMonitor(rect, bounds, monitors) : null;
        int? height = visible ? monitor is { } m ? HideRules.VisibleHeight(rect, m, true) : null : 0;
        return new(window.Handle, window.Class, pid, window.Process, visible, enabled, rect, monitor, height);
    }

    private Rect? MonitorBounds(nint monitor)
    {
        var info = new Native.MonitorInfo { Size = (uint)Marshal.SizeOf<Native.MonitorInfo>() };
        if (monitor != 0 && Native.GetMonitorInfo(monitor, ref info))
            return info.Bounds;
        log($"API failure GetMonitorInfo monitor=0x{monitor:X}");
        return null;
    }

    internal static uint PidOf(nint window)
    {
        Native.GetWindowThreadProcessId(window, out var pid);
        return pid;
    }

    internal static long ProcessStart(uint pid)
    {
        if (pid == 0)
            return 0;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    }

    private static string ProcessName(uint pid)
    {
        if (pid == 0)
            return "";
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName.ToLowerInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "";
        }
    }

    internal static string ClassOf(nint window)
    {
        var buffer = new StringBuilder(256);
        return Native.GetClassNameW(window, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    internal static string DesktopName()
    {
        var buffer = new StringBuilder(256);
        var desktop = Native.GetThreadDesktop(Native.GetCurrentThreadId());
        return desktop != 0 && Native.GetUserObjectInformationW(desktop, 2, buffer, (uint)(buffer.Capacity * sizeof(char)), out _)
            ? buffer.ToString()
            : "unknown";
    }

    internal static ForegroundWindow Identify(nint window)
    {
        if (window == 0)
            return new(0, "", "");
        var root = Native.GetAncestor(window, 2); // GA_ROOT
        if (root != 0)
            window = root;
        return new(window, ClassOf(window), ProcessName(PidOf(window)));
    }

    private bool Responsive(nint window)
    {
        const uint abortIfHungOrExited = 0x0002 | 0x0020;
        if (Native.SendMessageTimeout(window, 0, 0, 0, abortIfHungOrExited, 250, out _) != 0)
            return true;
        log($"API failure SendMessageTimeout(WM_NULL) hwnd=0x{window:X} error={Marshal.GetLastPInvokeError()}");
        return false;
    }

    internal static int ReadAppBar(Bar primary)
    {
        var data = AppBar(primary);
        return (int)Native.SHAppBarMessage(Native.GetState, ref data);
    }

    internal bool SetAppBar(Bar primary, int desired, Func<bool> mayChange)
    {
        if (!SameWindow(primary) || !Responsive(primary.Window) || !mayChange())
            return false;
        if (ReadAppBar(primary) == desired)
            return true;
        var data = AppBar(primary);
        data.Parameter = desired;
        var accepted = Native.SHAppBarMessage(Native.SetState, ref data);
        log($"ABM_SETSTATE desired=0x{desired:X} result={accepted}");
        if (accepted == 0)
            log("API failure SHAppBarMessage(ABM_SETSTATE)");
        return accepted != 0;
    }

    private static Native.AppBarData AppBar(Bar primary) =>
        new() { Size = (uint)Marshal.SizeOf<Native.AppBarData>(), Window = primary.Window };

    private static bool SameWindow(Bar bar) => PidOf(bar.Window) == bar.Pid && ClassOf(bar.Window) == bar.Class;

    internal void Apply(Bar bar, bool visible, bool enabled, string reason, Func<bool> mayChange)
    {
        if (!mayChange() || !SameWindow(bar))
            return;

        if (Native.IsWindowEnabled(bar.Window) != enabled)
        {
            if (Responsive(bar.Window) && mayChange() && SameWindow(bar))
            {
                log($"input hwnd=0x{bar.Handle:X} enabled={enabled} reason={reason}");
                // EnableWindow returns the prior disabled state. Read back the new state.
                Native.EnableWindow(bar.Window, enabled);
                if (Native.IsWindowEnabled(bar.Window) != enabled)
                    log($"API failure EnableWindow hwnd=0x{bar.Handle:X} desired={enabled}");
            }
        }

        if (!mayChange() || !SameWindow(bar))
            return;
        if (!visible && !enabled && Native.IsWindowEnabled(bar.Window))
            return;
        // Never show a taskbar that cannot take input; the next check retries.
        if (visible && enabled && !Native.IsWindowEnabled(bar.Window))
        {
            log($"show deferred hwnd=0x{bar.Handle:X} reason=input-not-restored");
            return;
        }

        if (Native.IsWindowVisible(bar.Window) != visible)
        {
            log($"visibility-request hwnd=0x{bar.Handle:X} action={(visible ? "show" : "hide")} reason={reason}");
            if (!Native.ShowWindowAsync(bar.Window, visible ? Native.ShowNoActivate : Native.Hide))
                log($"API failure ShowWindowAsync hwnd=0x{bar.Handle:X} error={Marshal.GetLastPInvokeError()}");
        }
    }

    internal void ReleaseFocus(nint taskbar)
    {
        if (Native.GetForegroundWindow() != taskbar && Native.GetAncestor(Native.GetForegroundWindow(), 2) != taskbar)
            return;
        var desktop = Native.GetShellWindow();
        if (desktop == 0 || !Native.SetForegroundWindow(desktop))
            log($"API failure SetForegroundWindow desktop=0x{desktop:X}");
        else
            log($"focus-request desktop=0x{desktop:X}");
    }

    internal static bool PointerOver(Bar[] bars) =>
        Native.GetCursorPos(out var point) && bars.Any(bar => bar.Visible && bar.Bounds is { } rect
            && point.X >= rect.Left && point.X < rect.Right && point.Y >= rect.Top && point.Y < rect.Bottom);

    internal static bool ModifierHeld() =>
        (Native.GetAsyncKeyState(0x10) & 0x8000) != 0 ||
        (Native.GetAsyncKeyState(0x11) & 0x8000) != 0 ||
        (Native.GetAsyncKeyState(0x12) & 0x8000) != 0 ||
        (Native.GetAsyncKeyState(0x5B) & 0x8000) != 0 ||
        (Native.GetAsyncKeyState(0x5C) & 0x8000) != 0;
}

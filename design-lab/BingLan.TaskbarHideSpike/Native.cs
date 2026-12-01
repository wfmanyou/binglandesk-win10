using System.Runtime.InteropServices;
using System.Text;

namespace BingLan.TaskbarHideSpike;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Rect(int Left, int Top, int Right, int Bottom)
{
    public override string ToString() => $"({Left},{Top},{Right},{Bottom})";
}

internal static class Native
{
    internal const uint Foreground = 0x0003, MinimizeStart = 0x0016;
    internal const uint ObjectShow = 0x8002, ObjectHide = 0x8003, LocationChange = 0x800B;
    internal const int Hide = 0, ShowNoActivate = 8;
    internal const uint GetState = 4, SetState = 10;
    internal const int AutoHide = 1;
    internal const uint WaitFailed = 0xFFFFFFFF, Quit = 0x0012;

    internal delegate bool EnumWindowProc(nint window, nint data);
    internal delegate bool EnumMonitorProc(nint monitor, nint dc, nint rect, nint data);
    internal delegate void WinEventProc(nint hook, uint type, nint window, int obj, int child, uint thread, uint time);
    internal delegate bool ConsoleHandler(uint type);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MonitorInfo
    {
        public uint Size;
        public Rect Bounds;
        public Rect WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AppBarData
    {
        public uint Size;
        public nint Window;
        public uint CallbackMessage, Edge;
        public Rect Bounds;
        public nint Parameter;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("user32", SetLastError = true)] internal static extern bool EnumWindows(EnumWindowProc callback, nint data);
    [DllImport("user32")] internal static extern bool EnumDisplayMonitors(nint dc, nint clip, EnumMonitorProc callback, nint data);
    [DllImport("user32", EntryPoint = "GetMonitorInfoW")] internal static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32")] internal static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32", SetLastError = true)] internal static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] internal static extern int GetClassNameW(nint window, StringBuilder name, int size);
    [DllImport("user32")] internal static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32")] internal static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] internal static extern bool IsWindow(nint window);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern nint FindWindowExW(nint parent, nint after, string className, string? title);
    [DllImport("user32")] internal static extern bool IsWindowEnabled(nint window);
    [DllImport("user32")] internal static extern bool EnableWindow(nint window, bool enabled);
    [DllImport("user32", SetLastError = true)] internal static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32")] internal static extern nint GetForegroundWindow();
    [DllImport("user32")] internal static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32")] internal static extern nint GetShellWindow();
    [DllImport("user32")] internal static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] internal static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] internal static extern bool GetCursorPos(out Point point);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    internal static extern nint SendMessageTimeout(nint window, uint msg, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);
    [DllImport("shell32")] internal static extern nuint SHAppBarMessage(uint message, ref AppBarData data);
    [DllImport("user32", SetLastError = true)]
    internal static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc callback, uint pid, uint thread, uint flags);
    [DllImport("user32", SetLastError = true)] internal static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32", EntryPoint = "PeekMessageW")] internal static extern bool PeekMessage(out Message msg, nint window, uint min, uint max, uint flags);
    [DllImport("user32", EntryPoint = "DispatchMessageW")] internal static extern nint DispatchMessage(ref Message msg);
    [DllImport("user32", SetLastError = true)]
    internal static extern uint MsgWaitForMultipleObjectsEx(uint count, nint[] handles, uint time, uint mask, uint flags);
    [DllImport("kernel32", SetLastError = true)] internal static extern bool SetConsoleCtrlHandler(ConsoleHandler callback, bool add);
    [DllImport("kernel32")] internal static extern uint GetCurrentThreadId();
    [DllImport("user32")] internal static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder value, uint bytes, out uint needed);
}

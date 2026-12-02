using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using BingLan.App.Interop;
using BingLan.Core.Dock;

namespace BingLan.App.Tray;

/// <summary>
/// Windows 10 原生托盘数据源与交互。
///
/// 原理（与 Win10 Explorer 自身行为完全一致）：
/// 1. 托盘图标本质是应用通过 Shell_NotifyIcon 注册到 Explorer 的 {hWnd, uID, uCallbackMessage}。
/// 2. TB_GETBUTTON（跨进程，Win10 有效，Win11 22H2+ 被禁）从 Explorer 的 ToolbarWindow32
///    （taskbar 常显区 + NotifyIconOverflowWindow 折叠区，两个都算）读出 TBBUTTON.dwData，
///    它指向 Explorer 内部的 TRAYDATA 结构：hWnd / uID / uCallbackMessage / uVersion / hIcon / szTip。
/// 3. 点击交互与 Win10 原生折叠区同路：折叠区/常显区本质都是 ToolbarWindow32，
///    原生点击 = 真实鼠标消息进入 Explorer 的工具栏 → Explorer 命中按钮 → Explorer 自行
///    派发回调给应用（版本语义、坐标、前台授权全部由系统处理，提权应用也有效）。
///    实现：向工具栏 SendMessage(WM_LBUTTONDOWN/WM_RBUTTONDOWN + UP, 按钮真实客户区坐标)。
///    Explorer 无响应时才降级为直发回调消息链兜底。
/// 4. hIcon 是应用注册的原生图标，szTip 是真实悬浮提示名。
/// </summary>
internal static class TrayNativeShell
{
    internal sealed record NativeIconInfo(long Hwnd, uint Uid, uint CallbackMessage, uint Version,
        uint Pid, string Name, string Source, BitmapSource? Artwork, Rect? ScreenRect = null,
        nint Toolbar = 0, Rect ToolbarRect = default);

    /// <summary>按钮在屏幕上的矩形（TB_GETITEMRECT + ClientToScreen）。</summary>
    internal readonly record struct Rect(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    private const uint TBGetButton = 0x0417;       // WM_USER+23
    private const uint TBButtonCount = 0x0418;     // WM_USER+24
    private const uint TBGetItemRect = 0x041D;     // WM_USER+29
    private const uint SmToAbortIfHung = 0x0002;
    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmWrite = 0x0020;
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;
    private const int NinSelect = 0x0404;          // NOTIFYICON_VERSION_4 左键事件
    private const int LeftButtonDoubleClick = 0x0203; // WM_LBUTTONDBLCLK

    private static readonly string[] SystemStatusKeywords =
    {
        "扬声器", "音量", "静音", "网络", "wlan", "wi-fi", "wifi", "home-5g",
        "电池", "蓝牙", "飞行模式", "输入法", "语言栏", "麦克风", "宋体",
    };
    private static readonly string[] NoiseNames =
    {
        "通知 V 形", "Notification Chevron", "Show Hidden Icons", "显示隐藏的图标",
    };

    internal static List<NativeIconInfo> ReadAll(uint explorerPid)
    {
        var result = new List<NativeIconInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var logPath = Path.Combine(Path.GetTempPath(), "binglan_tray.log");
        void Log(string msg)
        {
            try { File.AppendAllText(logPath, $"[NativeShell] {msg}{Environment.NewLine}"); } catch { }
        }

        // 1. 收集 Explorer 进程里的 ToolbarWindow32（它们是子窗口，EnumWindows 够不到；
        //    必须从 Shell_TrayWnd 递归走子窗口树 + NotifyIconOverflowWindow 直读。
        //    即使窗口隐藏，TB_* 消息也照常工作）
        var tray = Native.FindWindowW("Shell_TrayWnd", null);
        if (tray == 0) { Log("Shell_TrayWnd missing"); return result; }
        var toolbars = new List<(nint Hwnd, string Source)>();
        var visited = new HashSet<nint>();
        void CollectToolbars(nint parent, string source, int depth)
        {
            if (parent == 0 || depth > 6) return;
            for (nint child = Native.FindWindowExW(parent, 0, null, null);
                 child != 0 && toolbars.Count < 8;
                 child = Native.FindWindowExW(parent, child, null, null))
            {
                if (!visited.Add(child)) continue;
                if (Native.ClassName(child) == "ToolbarWindow32") toolbars.Add((child, source));
                else CollectToolbars(child, source, depth + 1);
            }
        }
        CollectToolbars(tray, "taskbar", 0);
        var overflow = Native.FindWindowW("NotifyIconOverflowWindow", null);
        if (overflow != 0)
        {
            var overflowTb = Native.FindWindowExW(overflow, 0, "ToolbarWindow32", null);
            if (overflowTb != 0) toolbars.Add((overflowTb, "overflow"));
        }
        Log($"toolbars={toolbars.Count}: {string.Join(", ", toolbars.Select(t => $"0x{t.Hwnd:X}({t.Source})"))}");
        if (toolbars.Count == 0) return result;

        var hProcess = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite, false, (int)explorerPid);
        if (hProcess == 0)
        {
            Log($"OpenProcess(explorer={explorerPid}) 失败 err={Marshal.GetLastWin32Error()} → 走原 fallback");
            return result;
        }
        try
        {
            var ourPid = Environment.ProcessId;
            foreach (var (toolbar, source) in toolbars)
            {
                var remote = VirtualAllocEx(hProcess, 0, 32, MemCommit | MemReserve, PageReadWrite);
                if (remote == 0) { Log("VirtualAllocEx 失败"); continue; }
                try
                {
                    SendMessageTimeoutW(toolbar, TBButtonCount, 0, 0, SmToAbortIfHung, 300, out var countPtr);
                    var count = (int)countPtr;
                    Log($"toolbar 0x{toolbar:X} ({source}) TB_BUTTONCOUNT={count}");
                    var buffer = new byte[32];
                    for (var i = 0; i < count && i < 256; i++)
                    {
                        try
                        {
                            if (!SendMessageTimeoutW(toolbar, TBGetButton, (nint)i, remote, SmToAbortIfHung, 300, out _)
                                || !ReadProcessMemory(hProcess, remote, buffer, buffer.Length, out _))
                            {
                                Log($"  [{i}] TB_GETBUTTON/读内存失败（Win11 会被 UIPI 拒绝）");
                                break;
                            }
                            var dwData = BitConverter.ToUInt64(buffer, 16);
                            if (dwData == 0) continue;
                            var data = new byte[320];
                            if (!ReadProcessMemory(hProcess, (nint)dwData, data, data.Length, out _)) continue;
                            var hWnd = BitConverter.ToInt64(data, 0);
                            var uid = BitConverter.ToUInt32(data, 8);
                            var cbMsg = BitConverter.ToUInt32(data, 12);
                            // 保留原始版本值：0/1=经典鼠标消息，3/4=NIN_SELECT/WM_CONTEXTMENU，
                            // 其他值说明该字段不可信（Click 里走探测 fallback）
                            var version = BitConverter.ToUInt32(data, 16);
                            var hIcon = BitConverter.ToInt64(data, 32);
                            var key = $"{hWnd:X}.{uid}";
                            if (!Native.IsWindow((nint)hWnd) || !seen.Add(key)) continue;
                            Native.GetWindowThreadProcessId((nint)hWnd, out var appPid);
                            if (appPid == 0 || appPid == ourPid) continue; // 跳过 BingLan 自己的图标
                            // 名称：szTip（应用注册的提示）→ toolbar 字符串池（iString 远程指针）→ 进程名
                            var szTipLen = 0;
                            while (szTipLen < 128 && BitConverter.ToUInt16(data, 40 + szTipLen * 2) != 0) szTipLen++;
                            var szTip = System.Text.Encoding.Unicode.GetString(data, 40, szTipLen * 2).Trim();
                            // TB_GETITEMRECT：按钮在工具栏内的客户区矩形（原生点击注入用）+ 屏幕矩形（光标定位用）
                            Rect? screenRect = null;
                            var toolbarRect = new Rect(0, 0, 0, 0);
                            var rectBuf = new byte[16];
                            if (SendMessageTimeoutW(toolbar, TBGetItemRect, (nint)i, remote, SmToAbortIfHung, 300, out _)
                                && ReadProcessMemory(hProcess, remote, rectBuf, rectBuf.Length, out _))
                            {
                                var rl = BitConverter.ToInt32(rectBuf, 0);
                                var rt = BitConverter.ToInt32(rectBuf, 4);
                                toolbarRect = new Rect(rl, rt, rl + BitConverter.ToInt32(rectBuf, 8), rt + BitConverter.ToInt32(rectBuf, 12));
                                var pt = new NativePoint { X = rl, Y = rt };
                                if (ClientToScreen(toolbar, ref pt))
                                {
                                    screenRect = new Rect(pt.X, pt.Y,
                                        pt.X + BitConverter.ToInt32(rectBuf, 8),
                                        pt.Y + BitConverter.ToInt32(rectBuf, 12));
                                }
                            }
                            var iString = BitConverter.ToUInt64(buffer, 24);
                            var tooltip = iString > 0x10000 ? ReadRemoteString(hProcess, (nint)iString) : null;
                            var name = tooltip is { Length: > 0 } ? tooltip.Trim() : szTip;
                            if (name.Length == 0)
                            {
                                try { name = System.Diagnostics.Process.GetProcessById((int)appPid).ProcessName ?? ""; }
                                catch { }
                            }
                            var lower = name.ToLowerInvariant();
                            if (name.Length == 0
                                || NoiseNames.Contains(name, StringComparer.OrdinalIgnoreCase)
                                || SystemStatusKeywords.Any(kw => lower.Contains(kw, StringComparison.Ordinal)))
                            {
                                Log($"  [{i}] 跳过 tip=\"{name}\" hwnd=0x{hWnd:X} uid={uid}");
                                continue;
                            }
                            var artwork = CopyIconArtwork(hIcon, Log);
                            Log($"  [{i}] ☑ tip=\"{name}\" hwnd=0x{hWnd:X} uid={uid} cb=0x{cbMsg:X} ver={version} icon={(hIcon != 0 ? "OK" : "null")} src={source} trect=({toolbarRect.Left},{toolbarRect.Top},{toolbarRect.Right},{toolbarRect.Bottom})");
                            result.Add(new NativeIconInfo(hWnd, uid, cbMsg, version, appPid, name, source, artwork, screenRect, toolbar, toolbarRect));
                        }
                        catch (Exception exception) { Log($"  [{i}] 异常: {exception.Message}"); }
                    }
                }
                finally { VirtualFreeEx(hProcess, remote, 0, MemRelease); }
            }
        }
        finally { CloseHandle(hProcess); }
        return result;
    }

    private static string? ReadRemoteString(nint process, nint address)
    {
        var buffer = new byte[512];
        if (!ReadProcessMemory(process, address, buffer, buffer.Length, out _)) return null;
        var len = 0;
        while (len < 256 && BitConverter.ToUInt16(buffer, len * 2) != 0) len++;
        return System.Text.Encoding.Unicode.GetString(buffer, 0, len * 2);
    }

    /// <summary>
    /// 托盘点击派发（全应用统一机制，零特判）。实验结论（见 Temp 下 testtray.log 探针）：
    /// - Explorer 折叠区工具栏会校验真实点击会话，注入/合成点击一律被忽略 → 不走注入
    /// - 直发回调消息应用都能收到；MSG.pt 等于发送时的系统光标位置 → 先把光标移到图标真实位置
    /// - 左键失败根因：应用（IDM/Steam/美图等 toggle 型）开窗需要 300-800ms，
    ///   200ms 等不到就补发第二次事件 = 开了又关 = 看起来"没反应"
    /// 修复：左键单一语义 NIN_SELECT 先发、等 800ms；确无响应再补发一次经典 LDOWN/LUP。
    /// 右键：回调 WM_CONTEXTMENU（一次生效）→ 经典 RBUTTONDOWN/UP → 直接 WM_CONTEXTMENU 兜底。
    /// </summary>
    private static readonly object ChainGate = new();
    private static readonly HashSet<long> ActiveChains = new();

    internal static void Click(NativeIconInfo icon, bool contextMenu)
    {
        var logPath = Path.Combine(Path.GetTempPath(), "binglan_tray.log");
        void Log(string msg)
        {
            try { File.AppendAllText(logPath, $"[NativeClick] {msg}{Environment.NewLine}"); } catch { }
        }
        var stamp = $"{DateTime.Now:HH:mm:ss.fff}";
        var hWnd = (nint)icon.Hwnd;
        var uid = (nint)icon.Uid;
        var message = icon.CallbackMessage;
        var before = SnapshotVisibleWindows(icon.Pid);
        MoveCursorToIcon(icon, out var moved, out var origin);
        // 关键：把前台权限授予应用（Explorer 派发前也这么做），调用方必须刚接收过输入
        if (!AllowSetForegroundWindow(icon.Pid))
            Log($"AllowSetForegroundWindow(pid={icon.Pid}) 失败 err={Marshal.GetLastWin32Error()}");

        if (contextMenu)
        {
            PostMessageLogged(hWnd, message, uid, (nint)Native.WM_CONTEXTMENU, Log);
            Log($"{stamp} RIGHT callback-contextmenu pid={icon.Pid} hwnd=0x{icon.Hwnd:X} uid={icon.Uid} cb=0x{message:X}");
        }
        else
        {
            PostMessageLogged(hWnd, message, uid, NinSelect, Log);
            Log($"{stamp} LEFT nin-select pid={icon.Pid} hwnd=0x{icon.Hwnd:X} uid={icon.Uid} cb=0x{message:X}");
        }

        var chainKey = icon.Hwnd ^ ((long)icon.Uid << 32);
        lock (ChainGate)
        {
            if (!ActiveChains.Add(chainKey)) return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                if (contextMenu) FallbackRight(icon, before, Log);
                else FallbackLeft(icon, before, Log);
            }
            catch (Exception exception) { Log($"fallback 异常: {exception.Message}"); }
            finally
            {
                lock (ChainGate) ActiveChains.Remove(chainKey);
                RestoreCursorSoon(moved, origin);
            }
        });
    }

    /// <summary>
    /// 终极原生方案：点击顶栏托盘图标时，把 Win10 原生折叠区（NotifyIconOverflowWindow）
    /// 直接展开到光标下，让用户亲手点击里面的真实图标。
    /// 实验结论（%TEMP%\testtray.log / binglan_tray.log）：Explorer 只派发"用户亲手点击"，
    /// 合成消息、SendInput 真实注入、UIA Invoke 全部被忽略 → 搬运原生折叠区是唯一 100% 原生路径。
    /// 优点：零消息合成、全应用一致、提权应用有效、右键菜单出现在原生位置。
    /// 折叠区打不开时降级为直发回调消息链（Click）。
    /// </summary>
    private static int _flyoverWatching;
    private static nint _flyoverForegroundAtShow;
    private static nint _flyoverWindow;
    private static nint _mouseHook;
    private static HookProc? _mouseHookProc;

    /// <summary>
    /// 展开前把折叠区窗口恢复系统默认外观：只清 DWM 暗色模式。
    /// 注意不要动 accent：实测对 Explorer 的窗口显式设 ACCENT_DISABLED 会触发
    /// 布局重排（展开成细长空面板），而且残留属性随 Explorer 重启已清空，无需每次重置。
    /// </summary>
    private static void ResetFlyoverAppearance(nint ov)
    {
        try
        {
            var dark = 0;
            NativeMethods.DwmSetWindowAttribute(ov, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        }
        catch { }
    }

    /// <summary>
    /// 等折叠区工具栏就绪（开机首次展开时 Explorer 可能还没把图标晋升进折叠区，
    /// 工具栏为空/未排布）。就绪标准：按钮数 > 0 或超时（600ms 内每 150ms 试一次）。
    /// </summary>
    private static void WaitForFlyoverToolbarReady(nint toolbar)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (SendMessageTimeoutW(toolbar, TBButtonCount, 0, 0, SmToAbortIfHung, 300, out var countPtr)
                    && countPtr > 0)
                {
                    return;
                }
            }
            catch { }

            Thread.Sleep(150);
        }
    }

    /// <summary>
    /// 展开后校验折叠区尺寸：开机首次展开时 Explorer 可能在我们 SetWindowPos 之后
    /// 又自行重排（细长空面板）。尺寸偏离目标超过 1/4 就按目标重设一次。
    /// </summary>
    private static void HealFlyoverSize(nint ov, int width, int height)
    {
        Thread.Sleep(120);
        if (!Native.IsWindow(ov) || !Native.IsWindowVisible(ov)) return;
        if (!GetWindowRect(ov, out var rect)) return;
        var w = rect.Right - rect.Left;
        var h = rect.Bottom - rect.Top;
        var tolW = Math.Max(24, width / 4);
        var tolH = Math.Max(24, height / 4);
        if (Math.Abs(w - width) > tolW || Math.Abs(h - height) > tolH)
        {
            SetWindowPos(ov, HWND_TOPMOST, 0, 0, width, height, 0x0002 | 0x0010 | 0x0040);   // NOMOVE | NOACTIVATE | SHOWWINDOW
        }
    }

    /// <summary>展开折叠区时所属的窗口（顶栏）：点击它不算"点外面"，由它自己的开合逻辑处理。</summary>
    internal static nint FlyoverOwnerWindow { get; set; }

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint SetWindowsHookExW(int idHook, HookProc proc, nint module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern nint GetModuleHandleW(string? name);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Win32Rect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct { public int X, Y; }

    private static bool ContainsPoint(Win32Rect rect, int x, int y) =>
        x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;

    /// <summary>
    /// 装低级鼠标钩子实现原生式关闭：点击折叠区以外的任何区域（含其他窗口、桌面）都收起；
    /// 点击折叠区内部和所属顶栏不收起（顶栏小三角由它自己的开合逻辑处理）。
    /// </summary>
    private static void InstallFlyoverClickGuard(nint ov)
    {
        UninstallFlyoverClickGuard();
        _flyoverWindow = ov;
        _mouseHookProc = FlyoverMouseHook;
        _mouseHook = SetWindowsHookExW(14 /* WH_MOUSE_LL */, _mouseHookProc, GetModuleHandleW(null), 0);
    }

    private static void UninstallFlyoverClickGuard()
    {
        if (_mouseHook != 0)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }
        _mouseHookProc = null;
    }

    /// <summary>游戏模式等场景强制摘掉全局低级鼠标钩子（若还挂着）。</summary>
    internal static void EnsureClickGuardReleased() => UninstallFlyoverClickGuard();

    private static nint FlyoverMouseHook(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var msg = (uint)wParam;
            // 左键/右键按下（客户区 + 非客户区标题栏）
            if (msg is 0x0201 or 0x0204 or 0x00A1 or 0x00A4)
            {
                var ov = _flyoverWindow != 0 && Native.IsWindow(_flyoverWindow)
                    ? _flyoverWindow
                    : Native.FindWindowW("NotifyIconOverflowWindow", null);
                if (ov == 0 || !Native.IsWindowVisible(ov))
                {
                    UninstallFlyoverClickGuard();   // 折叠区已不在，摘钩子
                }
                else
                {
                    var hs = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                    GetWindowRect(ov, out var flyoverRect);
                    if (!ContainsPoint(flyoverRect, hs.X, hs.Y))
                    {
                        var owner = FlyoverOwnerWindow;
                        var insideOwner = false;
                        if (owner != 0 && Native.IsWindow(owner))
                        {
                            GetWindowRect(owner, out var ownerRect);
                            insideOwner = ContainsPoint(ownerRect, hs.X, hs.Y);
                        }
                        if (!insideOwner)
                        {
                            ShowWindow(ov, 0);      // 点到折叠区以外 → 收起
                            UninstallFlyoverClickGuard();
                        }
                    }
                }
            }
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    internal static void OpenNativeFlyover(NativeIconInfo icon, bool fallbackContextMenu)
    {
        var logPath = Path.Combine(Path.GetTempPath(), "binglan_tray.log");
        void Log(string msg)
        {
            try { File.AppendAllText(logPath, $"[Flyover] {msg}{Environment.NewLine}"); } catch { }
        }
        try
        {
            var ov = Native.FindWindowW("NotifyIconOverflowWindow", null);
            var tb = ov != 0 ? Native.FindWindowExW(ov, 0, "ToolbarWindow32", null) : 0;
            if (ov == 0 || tb == 0)
            {
                Log("折叠区窗口不存在 → 直发兜底");
                Click(icon, fallbackContextMenu);
                return;
            }
            GetCursorPos(out var cur);
            // 1. 展示折叠区（不激活，避免抢前台）
            ShowWindow(ov, 8);   // SW_SHOWNA
            Thread.Sleep(80);
            // 2. 按内容尺寸调整窗口（工具栏按钮矩形即内容范围）
            var (contentW, contentH) = ReadLayoutBounds(tb);
            if (contentW > 0 && contentH > 0)
                SetWindowPos(ov, HWND_TOPMOST, 0, 0, contentW + 16, contentH + 16,
                    0x0002 | 0x0010 | 0x0040);   // NOMOVE | NOACTIVATE | SHOWWINDOW
            Thread.Sleep(150);
            // 3. 重读目标按钮矩形（尺寸变化可能重排），把按钮中心定位到光标下
            if (icon.Source == "overflow"
                && TryReadButtonRect(tb, (nint)icon.Hwnd, icon.Uid, out var rect)
                && rect.Width > 0 && rect.Height > 0)
            {
                var x = cur.X - (rect.Left + rect.Right) / 2;
                var y = cur.Y - (rect.Top + rect.Bottom) / 2;
                SetWindowPos(ov, HWND_TOPMOST, x, y, 0, 0, 0x0001 | 0x0010);   // NOSIZE | NOACTIVATE
                Log($"已展开: 目标按钮({rect.Left},{rect.Top},{rect.Right},{rect.Bottom})中心对齐光标({cur.X},{cur.Y}) hwnd=0x{icon.Hwnd:X} uid={icon.Uid}");
            }
            else
            {
                // 常显区图标不在折叠区 → 折叠区作为图标选择面板贴着光标下方展开
                SetWindowPos(ov, HWND_TOPMOST, cur.X - 8, cur.Y + 12, 0, 0, 0x0001 | 0x0010);
                Log($"已展开(选择面板模式): hwnd=0x{icon.Hwnd:X} uid={icon.Uid} src={icon.Source}");
            }
            _flyoverForegroundAtShow = DockNativeMethods.GetForegroundWindow();
            SetForegroundWindow(ov);
            StartFlyoverAutoHide(ov);
        }
        catch (Exception exception)
        {
            Log($"展开失败: {exception.Message} → 直发兜底");
            Click(icon, fallbackContextMenu);
        }
    }

    /// <summary>折叠区当前是否可见（顶栏按钮开合切换用）。</summary>
    internal static bool IsFlyoverVisible
    {
        get
        {
            var ov = Native.FindWindowW("NotifyIconOverflowWindow", null);
            return ov != 0 && Native.IsWindowVisible(ov);
        }
    }

    internal static void CloseFlyover()
    {
        var ov = Native.FindWindowW("NotifyIconOverflowWindow", null);
        if (ov != 0) ShowWindow(ov, 0);
        UninstallFlyoverClickGuard();
    }

    /// <summary>
    /// 把原生折叠区展开到顶栏"托盘"按钮旁（完全替代自研托盘面板）。
    /// above=true：折叠区底边贴 edgeY 向上展开；否则顶边贴 edgeY 向下。水平中心对齐 anchorCenterX。
    /// 展开后把前台交给折叠区（与原生飞出行为一致）。收起完全由用户控制：再点一次顶栏托盘小三角，
    /// 点图标/打开菜单/应用抢前台都不会自动关闭。
    /// </summary>
    internal static void OpenNativeFlyoverAt(double anchorCenterX, double edgeY, bool above)
    {
        var logPath = Path.Combine(Path.GetTempPath(), "binglan_tray.log");
        void Log(string msg)
        {
            try { File.AppendAllText(logPath, $"[Flyover] {msg}{Environment.NewLine}"); } catch { }
        }
        try
        {
            var ov = Native.FindWindowW("NotifyIconOverflowWindow", null);
            var tb = ov != 0 ? Native.FindWindowExW(ov, 0, "ToolbarWindow32", null) : 0;
            if (ov == 0 || tb == 0) { Log("折叠区窗口不存在"); return; }
            ResetFlyoverAppearance(ov);
            ShowWindow(ov, 8);   // SW_SHOWNA
            WaitForFlyoverToolbarReady(tb);
            Thread.Sleep(80);
            var (contentW, contentH) = ReadLayoutBounds(tb);
            if (contentW <= 0 || contentH <= 0) { contentW = 250; contentH = 160; }
            contentW += 16;
            contentH += 16;
            var x = (int)(anchorCenterX - contentW / 2.0);
            var y = (int)(above ? edgeY - contentH - 8 : edgeY + 8);
            SetWindowPos(ov, HWND_TOPMOST, x, y, contentW, contentH, 0x0010 | 0x0040);   // NOACTIVATE | SHOWWINDOW
            HealFlyoverSize(ov, contentW, contentH);
            // 关键：把前台交给折叠区（原生飞出的行为），这样"点外面收起"才成立、也不会闪退
            _flyoverForegroundAtShow = DockNativeMethods.GetForegroundWindow();
            SetForegroundWindow(ov);
            InstallFlyoverClickGuard(ov);
            StartFlyoverAutoHide(ov);
            Log($"已展开到顶栏旁 ({x},{y}) {contentW}x{contentH} above={above}");
        }
        catch (Exception exception) { Log($"展开失败: {exception.Message}"); }
    }

    /// <summary>折叠区收起完全由用户控制（再点一次顶栏托盘小三角），点图标/开菜单都不会自动关闭。</summary>
    private static void StartFlyoverAutoHide(nint ov)
    {
        if (Interlocked.Exchange(ref _flyoverWatching, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try
            {
                // 只兜底：折叠区被 Explorer 销毁/隐藏时结束看护，不主动收起
                while (true)
                {
                    if (!Native.IsWindow(ov) || !Native.IsWindowVisible(ov)) return;
                    Thread.Sleep(250);
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _flyoverWatching, 0); }
        });
    }

    /// <summary>
    /// 把原生折叠区展开到 DOCK 栏"托盘"图标旁（按 dock 所在边自动选择方向）。
    /// left/top/right/bottom 是按钮的屏幕物理像素矩形：
    /// Bottom → 上方展开；Top → 下方；Left → 右侧；Right → 左侧。
    /// </summary>
    internal static void OpenNativeFlyoverBeside(DockEdge edge, double left, double top, double right, double bottom)
    {
        var logPath = Path.Combine(Path.GetTempPath(), "binglan_tray.log");
        void Log(string msg)
        {
            try { File.AppendAllText(logPath, $"[Flyover] {msg}{Environment.NewLine}"); } catch { }
        }
        try
        {
            var ov = Native.FindWindowW("NotifyIconOverflowWindow", null);
            var tb = ov != 0 ? Native.FindWindowExW(ov, 0, "ToolbarWindow32", null) : 0;
            if (ov == 0 || tb == 0) { Log("折叠区窗口不存在"); return; }
            ResetFlyoverAppearance(ov);
            ShowWindow(ov, 8);   // SW_SHOWNA
            WaitForFlyoverToolbarReady(tb);
            Thread.Sleep(80);
            var (contentW, contentH) = ReadLayoutBounds(tb);
            if (contentW <= 0 || contentH <= 0) { contentW = 250; contentH = 160; }
            contentW += 16;
            contentH += 16;
            int x, y;
            switch (edge)
            {
                case DockEdge.Left:
                    x = (int)(right + 8);
                    y = (int)((top + bottom) / 2.0 - contentH / 2.0);
                    break;
                case DockEdge.Right:
                    x = (int)(left - contentW - 8);
                    y = (int)((top + bottom) / 2.0 - contentH / 2.0);
                    break;
                case DockEdge.Top:
                    x = (int)((left + right) / 2.0 - contentW / 2.0);
                    y = (int)(bottom + 8);
                    break;
                default:   // Bottom
                    x = (int)((left + right) / 2.0 - contentW / 2.0);
                    y = (int)(top - contentH - 8);
                    break;
            }
            SetWindowPos(ov, HWND_TOPMOST, x, y, contentW, contentH, 0x0010 | 0x0040);   // NOACTIVATE | SHOWWINDOW
            HealFlyoverSize(ov, contentW, contentH);
            // 关键：把前台交给折叠区（原生飞出的行为），这样"点外面收起"才成立、也不会闪退
            _flyoverForegroundAtShow = DockNativeMethods.GetForegroundWindow();
            SetForegroundWindow(ov);
            InstallFlyoverClickGuard(ov);
            StartFlyoverAutoHide(ov);
            Log($"已展开到 DOCK 图标旁 ({x},{y}) {contentW}x{contentH} edge={edge}");
        }
        catch (Exception exception) { Log($"展开失败: {exception.Message}"); }
    }

    /// <summary>枚举工具栏全部按钮矩形，返回内容宽高。</summary>
    private static (int W, int H) ReadLayoutBounds(nint toolbar)
    {
        uint pid;
        Native.GetWindowThreadProcessId(toolbar, out pid);
        var hProcess = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite, false, (int)pid);
        if (hProcess == 0) return (0, 0);
        var remote = VirtualAllocEx(hProcess, 0, 32, MemCommit | MemReserve, PageReadWrite);
        try
        {
            SendMessageTimeoutW(toolbar, TBButtonCount, 0, 0, SmToAbortIfHung, 300, out var countPtr);
            var count = (int)countPtr;
            var buffer = new byte[32];
            var maxR = 0; var maxB = 0;
            for (var i = 0; i < count && i < 256; i++)
            {
                if (!SendMessageTimeoutW(toolbar, TBGetButton, (nint)i, remote, SmToAbortIfHung, 300, out _)
                    || !ReadProcessMemory(hProcess, remote, buffer, buffer.Length, out _)) continue;
                if (!SendMessageTimeoutW(toolbar, TBGetItemRect, (nint)i, remote, SmToAbortIfHung, 300, out _)) continue;
                var rectBuf = new byte[16];
                if (!ReadProcessMemory(hProcess, remote, rectBuf, rectBuf.Length, out _)) continue;
                maxR = Math.Max(maxR, BitConverter.ToInt32(rectBuf, 8));
                maxB = Math.Max(maxB, BitConverter.ToInt32(rectBuf, 12));
            }
            return (maxR, maxB);
        }
        finally { VirtualFreeEx(hProcess, remote, 0, MemRelease); CloseHandle(hProcess); }
    }

    /// <summary>按应用注册的 {hWnd, uID} 定位折叠区里的按钮矩形（工具栏客户区坐标）。</summary>
    private static bool TryReadButtonRect(nint toolbar, nint appHwnd, uint uid, out Rect clientRect)
    {
        clientRect = default;
        uint pid;
        Native.GetWindowThreadProcessId(toolbar, out pid);
        var hProcess = OpenProcess(ProcessVmOperation | ProcessVmRead | ProcessVmWrite, false, (int)pid);
        if (hProcess == 0) return false;
        var remote = VirtualAllocEx(hProcess, 0, 32, MemCommit | MemReserve, PageReadWrite);
        try
        {
            SendMessageTimeoutW(toolbar, TBButtonCount, 0, 0, SmToAbortIfHung, 300, out var countPtr);
            var count = (int)countPtr;
            var buffer = new byte[32];
            for (var i = 0; i < count && i < 256; i++)
            {
                if (!SendMessageTimeoutW(toolbar, TBGetButton, (nint)i, remote, SmToAbortIfHung, 300, out _)
                    || !ReadProcessMemory(hProcess, remote, buffer, buffer.Length, out _)) continue;
                var dwData = BitConverter.ToUInt64(buffer, 16);
                if (dwData == 0) continue;
                var data = new byte[16];
                if (!ReadProcessMemory(hProcess, (nint)dwData, data, data.Length, out _)) continue;
                if (BitConverter.ToInt64(data, 0) != appHwnd || BitConverter.ToUInt32(data, 8) != uid) continue;
                var rectBuf = new byte[16];
                if (!SendMessageTimeoutW(toolbar, TBGetItemRect, (nint)i, remote, SmToAbortIfHung, 300, out _)
                    || !ReadProcessMemory(hProcess, remote, rectBuf, rectBuf.Length, out _)) return false;
                var l = BitConverter.ToInt32(rectBuf, 0);
                var t = BitConverter.ToInt32(rectBuf, 4);
                clientRect = new Rect(l, t, l + BitConverter.ToInt32(rectBuf, 8), t + BitConverter.ToInt32(rectBuf, 12));
                return true;
            }
            return false;
        }
        finally { VirtualFreeEx(hProcess, remote, 0, MemRelease); CloseHandle(hProcess); }
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int cmd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);

    private static readonly nint HWND_TOPMOST = -1;

    /// <summary>双击：经典风格 WM_LBUTTONDBLCLK + WM_LBUTTONUP。</summary>
    internal static void DoubleClick(NativeIconInfo icon)
    {
        var logPath = Path.Combine(Path.GetTempPath(), "binglan_tray.log");
        void Log(string msg)
        {
            try { File.AppendAllText(logPath, $"[NativeClick] {msg}{Environment.NewLine}"); } catch { }
        }
        var stamp = $"{DateTime.Now:HH:mm:ss.fff}";
        var hWnd = (nint)icon.Hwnd;
        var uid = (nint)icon.Uid;
        var message = icon.CallbackMessage;
        MoveCursorToIcon(icon, out var moved, out var origin);
        AllowSetForegroundWindow(icon.Pid);
        PostMessageLogged(hWnd, message, uid, LeftButtonDoubleClick, Log);
        PostMessageLogged(hWnd, message, uid, (nint)Native.WM_LBUTTONUP, Log);
        Log($"{stamp} DBLCLK pid={icon.Pid} hwnd=0x{icon.Hwnd:X} uid={icon.Uid} cb=0x{message:X}");
        RestoreCursorSoon(moved, origin);
    }

    private static void FallbackRight(NativeIconInfo icon, HashSet<nint> before, Action<string> log)
    {
        var hWnd = (nint)icon.Hwnd;
        var uid = (nint)icon.Uid;
        var message = icon.CallbackMessage;
        // 菜单已弹出（进程出现新的可见窗口）→ 主事件已生效，停止
        if (WaitForNewVisibleWindow(icon.Pid, before, 300)) return;
        // 经典鼠标消息（老式应用的托盘事件）
        PostMessageLogged(hWnd, message, uid, (nint)Native.WM_RBUTTONDOWN, log);
        PostMessageLogged(hWnd, message, uid, (nint)Native.WM_RBUTTONUP, log);
        log($"RIGHT classic fallback pid={icon.Pid} hwnd=0x{icon.Hwnd:X} uid={icon.Uid}");
        if (WaitForNewVisibleWindow(icon.Pid, before, 150)) return;
        // 最后兜底：真正的 WM_CONTEXTMENU 消息（lParam = 光标屏幕坐标）
        GetCursorPos(out var point);
        PostMessageLogged(hWnd, Native.WM_CONTEXTMENU, hWnd, (nint)(point.Y << 16 | (point.X & 0xFFFF)), log);
        log($"RIGHT direct-contextmenu fallback hwnd=0x{icon.Hwnd:X} cursor=({point.X},{point.Y})");
        WaitForNewVisibleWindow(icon.Pid, before, 150);
    }

    private static void FallbackLeft(NativeIconInfo icon, HashSet<nint> before, Action<string> log)
    {
        var hWnd = (nint)icon.Hwnd;
        var uid = (nint)icon.Uid;
        var message = icon.CallbackMessage;
        // 应用（IDM/Steam/美图等）开窗需要 300-800ms，必须给足时间再判定"无响应"，
        // 否则补发的第二次事件会把 toggle 型应用刚打开的窗口又关掉
        if (WaitForAppResponse(icon.Pid, before, 800)) { log($"LEFT ✔ NIN_SELECT 已响应 pid={icon.Pid}"); return; }
        // 老式 v0 应用不认 NIN_SELECT → 补发一次经典鼠标消息（只发一次，避免双事件）
        PostMessageLogged(hWnd, message, uid, (nint)Native.WM_LBUTTONDOWN, log);
        PostMessageLogged(hWnd, message, uid, (nint)Native.WM_LBUTTONUP, log);
        log($"LEFT classic retry pid={icon.Pid} hwnd=0x{icon.Hwnd:X} uid={icon.Uid}");
        if (WaitForAppResponse(icon.Pid, before, 800)) log($"LEFT ✔ classic 已响应 pid={icon.Pid}");
        else log($"LEFT ✖ 两种语义均无响应 pid={icon.Pid}（应用可能不使用标准托盘回调）");
    }

    private static void PostMessageLogged(nint hWnd, uint message, nint wParam, nint lParam, Action<string> log)
    {
        if (!Native.PostMessage(hWnd, message, wParam, lParam))
            log($"PostMessage(0x{hWnd:X}, 0x{message:X}) 失败 err={Marshal.GetLastWin32Error()}（ACCESS_DENIED=应用提权，UIPI 拦截）");
    }

    /// <summary>快照进程当前所有可见顶层窗口。</summary>
    private static HashSet<nint> SnapshotVisibleWindows(uint pid)
    {
        var set = new HashSet<nint>();
        Native.EnumWindows((window, _) =>
        {
            if (Native.IsWindowVisible(window)
                && Native.GetWindowThreadProcessId(window, out var windowPid) != 0
                && windowPid == pid) set.Add(window);
            return true;
        }, 0);
        return set;
    }

    /// <summary>等待进程出现新的可见窗口（菜单/弹窗激活的通用信号，兼容 #32768/Chrome/Qt 菜单）。</summary>
    private static bool WaitForNewVisibleWindow(uint pid, HashSet<nint> before, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (SnapshotVisibleWindows(pid).Any(window => !before.Contains(window))) return true;
            Thread.Sleep(25);
        }
        return false;
    }

    /// <summary>等待左键响应：进程获得前台焦点，或出现新的可见窗口。</summary>
    private static bool WaitForAppResponse(uint pid, HashSet<nint> before, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (DockNativeMethods.GetForegroundWindow() is { } foreground && foreground != 0
                && Native.GetWindowThreadProcessId(foreground, out var foregroundPid) != 0
                && foregroundPid == pid) return true;
            if (SnapshotVisibleWindows(pid).Any(window => !before.Contains(window))) return true;
            Thread.Sleep(25);
        }
        return false;
    }

    private static BitmapSource? CopyIconArtwork(long hIcon, Action<string> log)
    {
        if (hIcon == 0) return null;
        nint copied = 0;
        try
        {
            copied = CopyIcon(hIcon);
            if (copied == 0) return null;
            using var icon = System.Drawing.Icon.FromHandle(copied);
            using var bitmap = icon.ToBitmap();
            var source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                bitmap.GetHbitmap(), IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception exception)
        {
            log($"icon 复制失败: {exception.Message}");
            return null;
        }
        finally
        {
            if (copied != 0) DestroyIcon(copied);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAllocEx(nint process, nint address, nint size, uint type, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFreeEx(nint process, nint address, nint size, uint type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(nint process, nint baseAddress, byte[] buffer,
        nint size, out nint read);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendMessageTimeoutW(nint window, uint message, nint wParam, nint lParam,
        uint flags, uint timeout, out nint result);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CopyIcon(long hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint window, ref NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    /// <summary>
    /// 把光标移到图标在真实任务栏上的位置（很多应用校验光标坐标，不校验就忽略点击），
    /// 事件发完后在后台把光标还原。这和 Explorer 收到真实点击时"光标本来就在图标上"完全一致。
    /// </summary>
    private static void MoveCursorToIcon(NativeIconInfo icon, out bool moved, out NativePoint origin)
    {
        moved = false;
        GetCursorPos(out origin);
        if (icon.ScreenRect is not { } rect || rect.Width <= 0 || rect.Height <= 0) return;
        var point = new NativePoint { X = (rect.Left + rect.Right) / 2, Y = (rect.Top + rect.Bottom) / 2 };
        moved = SetCursorPos(point.X, point.Y);
    }

    private static void RestoreCursorSoon(bool moved, NativePoint origin)
    {
        if (!moved) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            SetCursorPos(origin.X, origin.Y);
        });
    }
}

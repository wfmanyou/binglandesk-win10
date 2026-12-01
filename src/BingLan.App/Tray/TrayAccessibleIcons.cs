using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Accessibility;
using Microsoft.Win32.SafeHandles;
using BingLan.App.Interop;

namespace BingLan.App.Tray;

internal enum TraySystemPanelKind { None, Network, Volume }

internal static class TrayAccessibleIcons
{
    private const uint ClientObject = 0xFFFFFFFC;
    private const int Self = 0;
    private const int PushButtonRole = 0x2B;
    private const int Unavailable = 0x1;
    private const int MaximumLegacyChildren = 256;
    private const uint MouseMove = 0x0200;
    private const uint LeftButtonDown = 0x0201;
    private const uint LeftButtonUp = 0x0202;
    private const uint RightButtonDown = 0x0204;
    private const uint RightButtonUp = 0x0205;
    private const uint SmToAbortIfHung = 0x0002;
    private const string InputSiteClass = "Windows.UI.Input.InputSite.WindowClass";
    private static readonly Guid AccessibleInterface = new("618736E0-3C3D-11CF-810C-00AA00389B71");

    internal static TrayEntry[] Read(nint tray, uint explorerPid, out bool failed)
    {
        failed = false;
        var dpi = TrayIconArtwork.SetThreadDpiAwarenessContext(-4);
        try
        {
            if (!TryOpenClient(tray, explorerPid, out var client, out var input))
            {
                failed = true;
                return [];
            }
            try
            {
                if (Native.ClassName(input) == "ToolbarWindow32")
                    return ReadLegacy(tray, explorerPid, out failed);
                var registered = TrayIconArtwork.ReadRegisteredIcons();
                if (registered is null)
                {
                    failed = true;
                    return [];
                }
                if (registered.Length == 0) return [];
                if (!GetWindowRect(tray, out var frame))
                {
                    failed = true;
                    return [];
                }
                var candidates = registered.Where(icon => frame.Contains(Center(icon.Bounds)))
                    .OrderBy(icon => icon.Bounds.Top).ThenBy(icon => icon.Bounds.Left).Take(128).ToArray();
                var allowUnavailable = !BingLan.App.Interop.DockNativeMethods.IsWindowEnabled(tray);
                return ReadCandidates(candidates, icon =>
                {
                    if (!HitButton(client, icon.Bounds, "", allowUnavailable, out var button, out _)) return null;
                    try
                    {
                        var name = button.get_accName(Self) ?? "";
                        if (name.Length > 4096) name = name[..4096];
                        return new TrayEntry(icon.Key, name, "taskbar", explorerPid, null, icon with { LegacyName = name });
                    }
                    finally { Marshal.ReleaseComObject(button); }
                }, out failed);
            }
            finally { Marshal.ReleaseComObject(client); }
        }
        catch (Exception exception) when (IsRecoverableAccessibilityFailure(exception))
        {
            failed = true;
            return [];
        }
        finally { if (dpi != 0) TrayIconArtwork.SetThreadDpiAwarenessContext(dpi); }
    }

    internal static TrayEntry[] ReadCandidates(IReadOnlyList<TrayRegisteredIcon> candidates,
        Func<TrayRegisteredIcon, TrayEntry?> read, out bool failed)
    {
        failed = false;
        var entries = new List<TrayEntry>();
        foreach (var icon in candidates)
        {
            try
            {
                if (read(icon) is { } entry) entries.Add(entry);
                else failed = true;
            }
            catch (Exception exception) when (IsRecoverableAccessibilityFailure(exception)) { failed = true; }
        }
        return entries.ToArray();
    }

    internal static string Invoke(TrayRegisteredIcon registration, uint explorerPid, bool contextMenu, CancellationToken cancellation)
    {
        var dpi = TrayIconArtwork.SetThreadDpiAwarenessContext(-4);
        try
        {
            if (registration.Owner == 0 && registration.IconGuid == Guid.Empty && !registration.IsVerifiedLegacy)
                return "legacy-unavailable";
            if (cancellation.IsCancellationRequested || (registration.Owner != 0
                && (Native.GetWindowThreadProcessId(registration.Owner, out var ownerPid) == 0 || ownerPid != registration.ProcessId)))
                return "element-unavailable";
            if ((registration.Owner != 0
                ? TrayIconArtwork.ReadRegisteredBounds(registration.Owner, registration.IconId, registration.IconGuid)
                : registration.Bounds) is not { } bounds
                || !TryOpenClient(Native.FindWindowW("Shell_TrayWnd", null), explorerPid, out var client, out var surface))
                return "element-unavailable";
            var input = surface;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (Native.ClassName(input) == "ToolbarWindow32")
                {
                    if (!registration.IsVerifiedLegacy) return "legacy-unavailable";
                    var allowUnavailable = !BingLan.App.Interop.DockNativeMethods.IsWindowEnabled(
                        Native.FindWindowW("Shell_TrayWnd", null));
                    if (!TryOpenLegacyToolbar(registration.LegacyToolbar, explorerPid, out var toolbar)) return "element-unavailable";
                    try
                    {
                        if (!HitLegacyButton(toolbar, registration, allowUnavailable, out var childId, out var freshBounds))
                            return "legacy-unavailable";
                        if (contextMenu)
                            return DispatchLegacyMouseAction(registration.LegacyToolbar, freshBounds,
                                contextMenu: true, explorerPid, cancellation);
                        // Explorer's accessibility default action is the same activation it
                        // applies to a real button press and still runs while full-hide leaves
                        // the bar SW_HIDE, where an injected screen click lands on the desktop.
                        cancellation.ThrowIfCancellationRequested();
                        try
                        {
                            toolbar.accDoDefaultAction(childId);
                            return "invoked";
                        }
                        catch (Exception exception) when (IsRecoverableAccessibilityFailure(exception)) { }
                        var messaged = DispatchLegacyMouseAction(registration.LegacyToolbar, freshBounds,
                            contextMenu: false, explorerPid, cancellation);
                        return messaged == "invoked"
                            ? messaged
                            : DispatchSystemButton(freshBounds, explorerPid, cancellation, registration.LegacyToolbar);
                    }
                    finally { Marshal.ReleaseComObject(toolbar); }
                }
                if (!HitButton(client, bounds, registration.LegacyName, allowUnavailable: false, out var button, out var currentBounds))
                    return "element-unavailable";
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (contextMenu)
                    {
                        var accessible = Marshal.GetIUnknownForObject(button);
                        try
                        {
                            var handle = cancellation.WaitHandle.SafeWaitHandle;
                            cancellation.ThrowIfCancellationRequested();
                            var result = BingLanTrayShowAccessibleContextMenu(accessible, input, explorerPid, handle);
                            return result >= 0 ? "context-requested" : $"context-error-0x{result:X8}";
                        }
                        finally { Marshal.Release(accessible); }
                    }
                    try
                    {
                        button.accDoDefaultAction(Self);
                        return "invoked";
                    }
                    catch (Exception exception) when (GetSystemPanelKind(registration.LegacyName) != TraySystemPanelKind.None
                        && IsRecoverableAccessibilityFailure(exception))
                    {
                        // XAML system buttons can reject the accessibility default action.
                        // A real click at the verified rectangle opens the same native flyout.
                        return DispatchSystemButton(currentBounds, explorerPid, cancellation);
                    }
                }
                finally { Marshal.ReleaseComObject(button); }
            }
            finally { Marshal.ReleaseComObject(client); }
        }
        catch (Exception exception) when (IsRecoverableAccessibilityFailure(exception)) { return "element-unavailable"; }
        finally { if (dpi != 0) TrayIconArtwork.SetThreadDpiAwarenessContext(dpi); }
    }

    private static bool TryOpenClient(nint tray, uint explorerPid,
        [NotNullWhen(true)] out IAccessible? client, out nint inputSite)
    {
        client = null;
        inputSite = 0;
        if (tray == 0 || Native.GetWindowThreadProcessId(tray, out var pid) == 0 || pid != explorerPid)
            return false;
        nint input = 0;
        Native.EnumChildWindows(tray, (child, _) =>
        {
            if (Native.ClassName(child) != InputSiteClass
                || Native.GetWindowThreadProcessId(child, out var owner) == 0 || owner != explorerPid) return true;
            input = child;
            return false;
        }, 0);
        var iid = AccessibleInterface;
        if (input != 0 && GetAccessibleClient(input, ClientObject, ref iid, out var accessible) == 0 && accessible is not null)
        {
            client = accessible;
            inputSite = input;
            return true;
        }
        return TryOpenFirstLegacyToolbar(tray, explorerPid, out client, out inputSite);
    }

    private static bool TryOpenFirstLegacyToolbar(nint tray, uint explorerPid,
        [NotNullWhen(true)] out IAccessible? client, out nint toolbar)
    {
        client = null;
        toolbar = 0;
        var toolbars = new List<nint>();
        CollectLegacyToolbars(tray, explorerPid, toolbars);
        foreach (var candidate in toolbars)
        {
            if (!TryOpenLegacyToolbar(candidate, explorerPid, out var accessible)) continue;
            client = accessible;
            toolbar = candidate;
            return true;
        }
        return false;
    }

    internal static bool HasLegacyToolbar(nint tray, uint explorerPid)
    {
        var toolbars = new List<nint>();
        CollectLegacyToolbars(tray, explorerPid, toolbars);
        return toolbars.Count > 0;
    }

    internal static TrayEntry[] ReadLegacy(nint tray, uint explorerPid, out bool failed)
    {
        var dpi = TrayIconArtwork.SetThreadDpiAwarenessContext(-4);
        try { return ReadLegacyToolbars(tray, explorerPid, out var entries, out failed); }
        finally { if (dpi != 0) TrayIconArtwork.SetThreadDpiAwarenessContext(dpi); }
    }

    private static TrayEntry[] ReadLegacyToolbars(nint tray, uint explorerPid,
        out List<TrayEntry> entries, out bool failed)
    {
        entries = [];
        failed = false;
        var toolbars = new List<nint>();
        CollectLegacyToolbars(tray, explorerPid, toolbars);
        // 去重：Shell_TrayWnd 可能同时作为 TrayNotifyWnd 的父窗口和 SecondaryTrayWnd 的父窗口
        // 导致同一个 ToolbarWindow32 被递归找到两次
        toolbars = toolbars.Distinct().ToList();
        failed = toolbars.Count == 0;
        foreach (var toolbarWindow in toolbars)
        {
            if (!TryOpenLegacyToolbar(toolbarWindow, explorerPid, out var toolbar))
            {
                failed = true;
                continue;
            }
            try
            {
                NativeToolbarCapture? capture = null;
                var toolbarEntries = ReadLegacyToolbar(toolbar, explorerPid, toolbarWindow, ref capture, out var toolbarFailed);
                entries.AddRange(toolbarEntries);
                failed |= toolbarFailed;
            }
            finally { Marshal.ReleaseComObject(toolbar); }
        }
        return entries.ToArray();
    }

    private static bool TryOpenLegacyToolbar(nint toolbar, uint explorerPid,
        [NotNullWhen(true)] out IAccessible? accessible)
    {
        accessible = null;
        if (toolbar == 0 || Native.ClassName(toolbar) != "ToolbarWindow32"
            || Native.GetWindowThreadProcessId(toolbar, out var ownerPid) == 0 || ownerPid != explorerPid)
            return false;
        var iid = AccessibleInterface;
        if (GetAccessibleClient(toolbar, ClientObject, ref iid, out var client) != 0 || client is null) return false;
        accessible = client;
        return true;
    }

    private static void CollectLegacyToolbars(nint parent, uint explorerPid, List<nint> toolbars)
    {
        // Tray buttons live inside TrayNotifyWnd. Other toolbars under the same taskbar
        // (task list, language bar) are not tray icons and must not be published as such.
        var notifyArea = Native.FindWindowExW(parent, 0, "TrayNotifyWnd", null);
        if (notifyArea != 0)
        {
            CollectToolbarsWithin(notifyArea, explorerPid, toolbars);
        }
        else if (Native.ClassName(parent) is "NotifyIconOverflowWindow" or "Shell_SecondaryTrayWnd")
        {
            CollectToolbarsWithin(parent, explorerPid, toolbars);
        }
    }

    private static void CollectToolbarsWithin(nint parent, uint explorerPid, List<nint> toolbars)
    {
        if (toolbars.Count >= MaximumLegacyChildren) return;
        Native.EnumChildWindows(parent, (child, _) =>
        {
            if (Native.GetWindowThreadProcessId(child, out var owner) == 0 || owner != explorerPid) return true;
            if (Native.ClassName(child) == "ToolbarWindow32") toolbars.Add(child);
            else CollectToolbarsWithin(child, explorerPid, toolbars);
            return toolbars.Count < MaximumLegacyChildren;
        }, 0);
    }

    private static TrayEntry[] ReadLegacyToolbar(IAccessible toolbar, uint explorerPid, nint toolbarWindow,
        ref NativeToolbarCapture? capture, out bool failed)
    {
        var entries = new List<TrayEntry>();
        failed = false;
        var allowUnavailable = !BingLan.App.Interop.DockNativeMethods.IsWindowEnabled(toolbarWindow);
        try
        {
            for (var id = 1; id <= Math.Min(toolbar.accChildCount, MaximumLegacyChildren); id++)
            {
                try
                {
                    if (toolbar.get_accRole(id) is not int role || role != PushButtonRole
                        || (!allowUnavailable && toolbar.get_accState(id) is int state && (state & Unavailable) != 0)) continue;
                    toolbar.accLocation(out var x, out var y, out var width, out var height, id);
                    if (width <= 0 || height <= 0)
                    {
                        failed = true;
                        continue;
                    }
                    var bounds = new Rect(x, y, width, height);
                    var name = toolbar.get_accName(id) ?? "";
                    if (name.Length > 4096) name = name[..4096];

                    // ===== 过滤系统状态图标（顶栏已有独立显示）=====
                    // 扬声器、音量、网络、WLAN、Wi-Fi、电池、电源、蓝牙、飞行模式
                    var lowerName = name.ToLowerInvariant();
                    if (IsSystemStatusIcon(lowerName)) continue;

                    var artwork = ReadNativeLegacyArtwork(toolbarWindow, explorerPid, bounds, ref capture);

                    // ===== 日志：诊断 NativeArtwork 是否成功 =====
                    try {
                        var logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log");
                        System.IO.File.AppendAllText(logPath,
                            $"[{DateTime.Now:HH:mm:ss.fff}] [MSAA] 按钮 id={id} name=\"{name}\" bounds=({x},{y},{width}x{height}) NativeArtwork={(artwork is not null ? $"OK {artwork.PixelWidth}x{artwork.PixelHeight}" : "NULL")}{Environment.NewLine}");
                    } catch { }

                    var registration = new TrayRegisteredIcon(0, explorerPid, (uint)id, Guid.Empty, bounds,
                        toolbarWindow, name, artwork);
                    entries.Add(new TrayEntry(registration.Key, name, "taskbar", explorerPid, null, registration));
                }
                catch (Exception exception) when (IsRecoverableAccessibilityFailure(exception)) { failed = true; }
            }
        }
        catch (Exception exception) when (IsRecoverableAccessibilityFailure(exception)) { failed = true; }
        return entries.ToArray();
    }

    private static BitmapSource? ReadNativeLegacyArtwork(nint toolbarWindow, uint explorerPid,
        Rect bounds, ref NativeToolbarCapture? capture)
    {
        if (toolbarWindow == 0 || bounds.Width <= 0 || bounds.Height <= 0
            || Native.ClassName(toolbarWindow) != "ToolbarWindow32"
            || Native.GetWindowThreadProcessId(toolbarWindow, out var pid) == 0 || pid != explorerPid) return null;

        // Explorer owns the image list and TB_GETBUTTON has no automatic cross-process
        // pointer marshalling. Let Explorer paint its own toolbar into local memory instead.
        // 如果 toolbar 位图还没 capture，或者当前 bounds 位置不在已 capture 的 toolbar 范围内 → 重新 capture
        var needCapture = capture is null;
        if (!needCapture && capture is { } existingCapture)
        {
            // 检查 bounds 的中心点是否还在已 capture 的 toolbarWindow 位图范围内
            var toolbarBounds = existingCapture.Bounds;
            var centerX = bounds.X + bounds.Width / 2;
            var centerY = bounds.Y + bounds.Height / 2;
            if (centerX < toolbarBounds.Left || centerX > toolbarBounds.Right
                || centerY < toolbarBounds.Top || centerY > toolbarBounds.Bottom)
            {
                needCapture = true;
            }
        }
        if (needCapture) {
            capture = CaptureNativeToolbar(toolbarWindow);
            try {
                var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log");
                System.IO.File.AppendAllText(lp,
                    $"[ReadNativeLegacyArtwork] needCapture={needCapture} capture={(capture is null ? "NULL" : $"OK {capture!.Width}x{capture!.Height}")} bounds=({bounds.Left},{bounds.Top},{bounds.Width}x{bounds.Height}){Environment.NewLine}");
            } catch { }
        }

        if (capture is not { } toolbar
            || !TryGetNativeCrop(bounds, toolbar.Bounds, toolbar.Width, toolbar.Height, out var crop)) return null;
        var x = crop.X;
        var y = crop.Y;
        var width = crop.Width;
        var height = crop.Height;
        var pixels = new byte[width * height * 4];
        var first = toolbar.Offset(x, y);
        var backgroundR = toolbar.Pixels[first + 2];
        var backgroundG = toolbar.Pixels[first + 1];
        var backgroundB = toolbar.Pixels[first];
        var hasVisiblePixel = false;
        for (var row = 0; row < height; row++)
        {
            for (var column = 0; column < width; column++)
            {
                var source = toolbar.Offset(x + column, y + row);
                var destination = (row * width + column) * 4;
                var b = toolbar.Pixels[source];
                var g = toolbar.Pixels[source + 1];
                var r = toolbar.Pixels[source + 2];
                var a = toolbar.Pixels[source + 3];
                if (Math.Abs(b - backgroundB) <= 40
                    && Math.Abs(g - backgroundG) <= 40 && Math.Abs(r - backgroundR) <= 40) a = 0;
                pixels[destination] = b;
                pixels[destination + 1] = g;
                pixels[destination + 2] = r;
                pixels[destination + 3] = a;
                hasVisiblePixel |= a != 0;
            }
        }
        if (!hasVisiblePixel) return null;
        // ===== trim + 正方形裁剪 =====
        // 1. trim 出非透明像素边界框
        var minX = width; var minY = height; var maxX = -1; var maxY = -1;
        for (var row = 0; row < height; row++)
            for (var column = 0; column < width; column++)
                if (pixels[(row * width + column) * 4 + 3] != 0)
                { minX = Math.Min(minX, column); minY = Math.Min(minY, row); maxX = Math.Max(maxX, column); maxY = Math.Max(maxY, row); }
        var trimmedW = maxX - minX + 1;
        var trimmedH = maxY - minY + 1;
        if (trimmedW <= 0 || trimmedH <= 0) return null;

        // 2. 扩展裁剪框到正方形（取较大边），保持居中
        var squareSize = Math.Max(trimmedW, trimmedH);
        var cx = (minX + maxX) / 2.0;
        var cy = (minY + maxY) / 2.0;
        var half = squareSize / 2.0;
        // 边界保护：确保不超出原始 bounds
        var sqMinX = Math.Max(0, (int)Math.Round(cx - half));
        var sqMinY = Math.Max(0, (int)Math.Round(cy - half));
        var sqMaxX = Math.Min(width - 1, sqMinX + squareSize - 1);
        var sqMaxY = Math.Min(height - 1, sqMinY + squareSize - 1);
        var finalW = sqMaxX - sqMinX + 1;
        var finalH = sqMaxY - sqMinY + 1;

        // 3. 从原始 pixels 里拷贝正方形区域
        var finalPixels = new byte[finalW * finalH * 4];
        for (var row = 0; row < finalH; row++)
        {
            var srcRow = sqMinY + row;
            Array.Copy(pixels, (srcRow * width + sqMinX) * 4, finalPixels, row * finalW * 4, finalW * 4);
        }
        var cropped = BitmapSource.Create(finalW, finalH, 96, 96, PixelFormats.Pbgra32, null, finalPixels, finalW * 4);
        cropped.Freeze();
        try { var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log"); System.IO.File.AppendAllText(lp, $"[ReadNativeLegacyArtwork] crop=({sqMinX},{sqMinY})→{finalW}x{finalH} bg({backgroundR},{backgroundG},{backgroundB}){Environment.NewLine}"); } catch { }
        return cropped;
    }

    private static NativeToolbarCapture? CaptureNativeToolbar(nint toolbarWindow)
    {
        // Full taskbar hide leaves the toolbar SW_HIDE; PrintWindow 对 SW_HIDE 窗口可能抓到
        // 全背景色（uniform=True），所以不管 attempt 几，一律先 ShowWindow(SW_SHOWNA) +
        // RedrawWindow 强制重绘，再 PrintWindow。最多 5 次 retry。
        const int MaxRetries = 5;
        for (var attempt = 0; attempt < MaxRetries; attempt++)
        {
            if (attempt > 0) System.Threading.Thread.Sleep(60 * attempt);
            if (!GetWindowRect(toolbarWindow, out var bounds)) return null;
            var width = bounds.Right - bounds.Left;
            var height = bounds.Bottom - bounds.Top;
            if (width is <= 0 or > 4096 || height is <= 0 or > 256) return null;

            // === 关键：每次都先 ShowWindow + RedrawWindow ===
            var sw1 = ShowWindow(toolbarWindow, 8); // SW_SHOWNA = 8
            var redraw = RedrawWindow(toolbarWindow, 0, 0, 0x81);
            System.Threading.Thread.Sleep(10);
            var sw2 = ShowWindow(toolbarWindow, 5); // SW_SHOW = 5 (保险，真激活一次)
            RedrawWindow(toolbarWindow, 0, 0, 0x81);
            System.Threading.Thread.Sleep(15);

            var isVis = NativeMethods.IsWindowVisible(toolbarWindow);
            try { var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log"); System.IO.File.AppendAllText(lp, $"[Capture] a={attempt+1} ShowNA={sw1} Redraw={redraw} Show={sw2} vis={isVis}{Environment.NewLine}"); } catch { }

            var memory = CreateCompatibleDC(0);
            nint bitmap = 0;
            nint original = 0;
            try
            {
                var info = new BitmapInfo { Size = 40, Width = width, Height = -height,
                    Planes = 1, BitCount = 32, Compression = 0, ImageSize = (uint)(width * height * 4) };
                bitmap = CreateDIBSection(memory, ref info, 0, out var bits, 0, 0);
                if (bitmap == 0 || bits == 0) return null;
                original = SelectObject(memory, bitmap);

                uint pwFlag = attempt switch { 0 => 2, 1 => 0, 2 => 2, 3 => 0, _ => 2 };

                var pw = PrintWindow(toolbarWindow, memory, pwFlag);
                GdiFlush();
                var pixels = new byte[width * height * 4];
                Marshal.Copy(bits, pixels, 0, pixels.Length);
                var uniform = pixels.All(value => value == pixels[0]);
                var nonBg = 0;
                var bgB = pixels[0];
                var bgG = pixels[1];
                var bgR = pixels[2];
                for (int i = 0; i < pixels.Length; i += 4)
                    if (Math.Abs(pixels[i]-bgB) > 30 || Math.Abs(pixels[i+1]-bgG) > 30 || Math.Abs(pixels[i+2]-bgR) > 30)
                        nonBg++;
                try { var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log"); System.IO.File.AppendAllText(lp, $"[Capture] a={attempt+1} flag={pwFlag} vis={isVis} uniform={uniform} nonBg={nonBg}/{width*height} hwnd=0x{toolbarWindow:X8} size={width}x{height}{Environment.NewLine}"); } catch { }
                if (pw && !uniform && nonBg > 5)
                {
                    return new NativeToolbarCapture(new Rect(bounds.Left, bounds.Top, width, height), pixels);
                }
            }
            catch (Exception exception) when (exception is ArgumentException or OverflowException) { return null; }
            finally
            {
                if (original != 0 && bitmap != 0) SelectObject(memory, original);
                if (bitmap != 0) DeleteObject(bitmap);
                DeleteDC(memory);
            }
        }
        return null;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(nint hWnd, nint lprcUpdate, nint hrgnUpdate, uint flags);

    private sealed record NativeToolbarCapture(Rect Bounds, byte[] Pixels)
    {
        internal int Width => (int)Bounds.Width;
        internal int Height => (int)Bounds.Height;
        internal int Offset(int x, int y) => (y * Width + x) * 4;
    }

    internal static bool TryGetNativeCrop(Rect iconBounds, Rect bitmapBounds, int pixelWidth, int pixelHeight,
        out Int32Rect crop)
    {
        crop = default;
        if (pixelWidth <= 0 || pixelHeight <= 0
            || !HasFiniteArea(iconBounds) || !HasFiniteArea(bitmapBounds)
            || bitmapBounds.Width != pixelWidth || bitmapBounds.Height != pixelHeight)
        {
            try {
                var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log");
                System.IO.File.AppendAllText(lp,
                    $"[{DateTime.Now:HH:mm:ss.fff}] [TryGetNativeCrop] FAIL bounds mismatch: bitmapBounds=({bitmapBounds.Left},{bitmapBounds.Top},{bitmapBounds.Width}x{bitmapBounds.Height}) pixels={pixelWidth}x{pixelHeight} iconBounds=({iconBounds.Left},{iconBounds.Top},{iconBounds.Width}x{iconBounds.Height}){Environment.NewLine}");
            } catch { }
            return false;
        }
        var left = Math.Max((int)Math.Ceiling(iconBounds.Left), (int)bitmapBounds.Left);
        var top = Math.Max((int)Math.Ceiling(iconBounds.Top), (int)bitmapBounds.Top);
        var right = Math.Min((int)Math.Floor(iconBounds.Right), (int)bitmapBounds.Right);
        var bottom = Math.Min((int)Math.Floor(iconBounds.Bottom), (int)bitmapBounds.Bottom);
        if (right <= left || bottom <= top)
        {
            try {
                var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log");
                System.IO.File.AppendAllText(lp,
                    $"[{DateTime.Now:HH:mm:ss.fff}] [TryGetNativeCrop] FAIL no overlap: icon=({iconBounds.Left},{iconBounds.Top},{iconBounds.Right},{iconBounds.Bottom}) bitmap=({bitmapBounds.Left},{bitmapBounds.Top},{bitmapBounds.Right},{bitmapBounds.Bottom}) overlap=({left},{top},{right},{bottom}){Environment.NewLine}");
            } catch { }
            return false;
        }
        crop = new Int32Rect(left - (int)bitmapBounds.Left, top - (int)bitmapBounds.Top, right - left, bottom - top);
        return true;
    }

    private static bool HasFiniteArea(Rect bounds) => !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0
        && double.IsFinite(bounds.Left) && double.IsFinite(bounds.Top)
        && double.IsFinite(bounds.Right) && double.IsFinite(bounds.Bottom);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        internal int Size, Width, Height;
        internal short Planes, BitCount;
        internal uint Compression, ImageSize;
        internal int XPelsPerMeter, YPelsPerMeter, ColorsUsed, ColorsImportant;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(nint window, nint dc, uint flags);
    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();

    internal static bool LegacyButtonMatches(TrayRegisteredIcon registered, string currentName, Rect currentBounds) =>
        registered.IsVerifiedLegacy
        && string.Equals(currentName, registered.LegacyName, StringComparison.Ordinal)
        && currentBounds.Width > 0 && currentBounds.Height > 0
        && TrayIconArtwork.MatchBounds(currentBounds, registered.Bounds);

    private static bool HitLegacyButton(IAccessible toolbar, TrayRegisteredIcon registered, bool allowUnavailable,
        out int childId, out Rect currentBounds)
    {
        childId = 0;
        currentBounds = Rect.Empty;
        if (!registered.IsVerifiedLegacy) return false;
        try
        {
            if (registered.IconId < 1 || registered.IconId > toolbar.accChildCount
                || toolbar.get_accRole((int)registered.IconId) is not int role || role != PushButtonRole) return false;
            toolbar.accLocation(out var x, out var y, out var width, out var height, (int)registered.IconId);
            if (width <= 0 || height <= 0
                || !TrayIconArtwork.MatchBounds(new Rect(x, y, width, height), registered.Bounds)
                || (!allowUnavailable && toolbar.get_accState((int)registered.IconId) is int state && (state & Unavailable) != 0)) return false;
            var name = toolbar.get_accName((int)registered.IconId) ?? "";
            var bounds = new Rect(x, y, width, height);
            if (!LegacyButtonMatches(registered, name, bounds)) return false;
            childId = (int)registered.IconId;
            currentBounds = bounds;
            return true;
        }
        catch (Exception exception) when (IsRecoverableAccessibilityFailure(exception)) { return false; }
    }

    private static string DispatchLegacyMouseAction(nint toolbar, Rect bounds, bool contextMenu,
        uint explorerPid, CancellationToken cancellation)
    {
        // 用 SendMessageTimeoutW 发到 ToolbarWindow32（不移动真实鼠标！面板不会失焦）
        // Win10 原生 Explorer 托盘就是这么交互的：MouseMove → ButtonDown → ButtonUp
        var center = Center(bounds);
        // bounds 是屏幕绝对坐标，GetWindowRect 拿 toolbar 屏幕 rect，转相对坐标
        if (!GetWindowRect(toolbar, out var toolbarRect))
            return contextMenu ? "context-error" : "element-unavailable";
        var relX = (int)center.X - toolbarRect.Left;
        var relY = (int)center.Y - toolbarRect.Top;
        cancellation.ThrowIfCancellationRequested();
        try { var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log"); System.IO.File.AppendAllText(lp, $"[LegacyMouse] {(contextMenu?"RIGHT":"LEFT")} toolbar=0x{toolbar:X} rel=({relX},{relY}) screen=({(int)center.X},{(int)center.Y}) toolbarRect=({toolbarRect.Left},{toolbarRect.Top},{toolbarRect.Right - toolbarRect.Left}x{toolbarRect.Bottom - toolbarRect.Top}){Environment.NewLine}"); } catch { }

        var lParam = (nint)(relY << 16 | (relX & 0xFFFF));
        nint moveResult = 0, downResult = 0, upResult = 0;
        // 1. 先发 WM_MOUSEMOVE（让 toolbar 更新 hover 状态）
        SendMessageTimeoutW(toolbar, MouseMove, 0, lParam, SmToAbortIfHung, 200, out moveResult);
        // 2. 再发 ButtonDown
        SendMessageTimeoutW(toolbar, contextMenu ? RightButtonDown : LeftButtonDown, 1, lParam, SmToAbortIfHung, 200, out downResult);
        // 3. 最后 ButtonUp
        SendMessageTimeoutW(toolbar, contextMenu ? RightButtonUp : LeftButtonUp, 0, lParam, SmToAbortIfHung, 200, out upResult);
        try { var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log"); System.IO.File.AppendAllText(lp, $"[LegacyMouse] move={moveResult} down={downResult} up={upResult}{Environment.NewLine}"); } catch { }
        return contextMenu ? "context-requested" : "invoked";
    }

    private static bool HitButton(IAccessible client, Rect registered, string expectedName, bool allowUnavailable,
        [NotNullWhen(true)] out IAccessible? button, out Rect currentBounds)
    {
        button = null;
        currentBounds = Rect.Empty;
        var center = Center(registered);
        object? hit = null;
        try
        {
            hit = client.accHitTest((int)center.X, (int)center.Y);
            // XAML may hit the button's image first. Only climb within the fragment to the real button.
            for (var depth = 0; depth < 3 && hit is IAccessible node; depth++)
            {
                if (node.get_accRole(Self) is int role && role == PushButtonRole)
                {
                    node.accLocation(out var x, out var y, out var width, out var height, Self);
                    if (width > 0 && height > 0 && TrayIconArtwork.MatchBounds(new Rect(x, y, width, height), registered)
                        && (allowUnavailable || (node.get_accState(Self) is int state && (state & Unavailable) == 0)))
                    {
                        var name = node.get_accName(Self) ?? "";
                        if (expectedName.Length > 0 && !string.Equals(name, expectedName, StringComparison.Ordinal)) return false;
                        button = node;
                        currentBounds = new Rect(x, y, width, height);
                        hit = null;
                        return true;
                    }
                    return false;
                }
                var parent = node.accParent;
                Marshal.ReleaseComObject(node);
                hit = parent;
            }
            return false;
        }
        catch (Exception exception) when (IsRecoverableAccessibilityFailure(exception)) { return false; }
        finally { if (hit is not null && Marshal.IsComObject(hit)) Marshal.ReleaseComObject(hit); }
    }

    // This classifies a label only. Callers must still verify the live runtime ID or
    // toolbar child, process and physical rectangle before invoking anything.
    internal static TraySystemPanelKind GetSystemPanelKind(string name)
    {
        if (name.Contains("网络", StringComparison.Ordinal)
            || name.Contains("Network", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Internet", StringComparison.OrdinalIgnoreCase))
            return TraySystemPanelKind.Network;
        if (name.Contains("音量", StringComparison.Ordinal)
            || name.Contains("扬声器", StringComparison.Ordinal)
            || name.Contains("Volume", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Speaker", StringComparison.OrdinalIgnoreCase))
            return TraySystemPanelKind.Volume;
        return TraySystemPanelKind.None;
    }

    internal static string DispatchSystemButton(Rect bounds, uint explorerPid, CancellationToken cancellation,
        nint expectedToolbar = 0)
    {
        var dpi = TrayIconArtwork.SetThreadDpiAwarenessContext(-4);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (!HasFiniteArea(bounds) || explorerPid == 0) return "element-unavailable";
            var trays = new List<nint>();
            Native.EnumWindows((window, _) =>
            {
                if (Native.ClassName(window) is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd")) return true;
                if (Native.GetWindowThreadProcessId(window, out var pid) != 0 && pid == explorerPid) trays.Add(window);
                return true;
            }, 0);
            var center = Center(bounds);
            var tray = trays.FirstOrDefault(candidate =>
            {
                if (!Native.IsWindowVisible(candidate) || !GetWindowRect(candidate, out var frame)
                    || !frame.Contains(center)) return false;
                return expectedToolbar == 0 || GetAncestor(expectedToolbar, 2) == candidate;
            });
            if (tray == 0) return "element-unavailable";
            var virtualLeft = GetSystemMetrics(SmXvirtualScreen);
            var virtualTop = GetSystemMetrics(SmYvirtualScreen);
            var virtualWidth = GetSystemMetrics(SmCxvirtualScreen);
            var virtualHeight = GetSystemMetrics(SmCyvirtualScreen);
            if (virtualWidth <= 1 || virtualHeight <= 1) return "element-unavailable";
            var x = (int)Math.Round(((Center(bounds).X - virtualLeft) * 65535d) / (virtualWidth - 1));
            var y = (int)Math.Round(((Center(bounds).Y - virtualTop) * 65535d) / (virtualHeight - 1));
            cancellation.ThrowIfCancellationRequested();
            if (SendInput(1, [MouseInputPacket.Move(x, y)], Marshal.SizeOf<InputPacket>()) != 1)
                return "element-unavailable";
            Thread.Sleep(80);
            cancellation.ThrowIfCancellationRequested();
            if (SendInput(1, [MouseInputPacket.Button(MouseInputDown)], Marshal.SizeOf<InputPacket>()) != 1)
                return "element-unavailable";
            Thread.Sleep(60);
            cancellation.ThrowIfCancellationRequested();
            if (SendInput(1, [MouseInputPacket.Button(MouseInputUp)], Marshal.SizeOf<InputPacket>()) == 1)
                return "invoked";
            _ = SendInput(1, [MouseInputPacket.Button(MouseInputUp)], Marshal.SizeOf<InputPacket>());
            return "element-unavailable";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (IsRecoverableAccessibilityFailure(exception)) { return "element-unavailable"; }
        finally { if (dpi != 0) TrayIconArtwork.SetThreadDpiAwarenessContext(dpi); }
    }

    private const int SmXvirtualScreen = 76;
    private const int SmYvirtualScreen = 77;
    private const int SmCxvirtualScreen = 78;
    private const int SmCyvirtualScreen = 79;
    private const uint MouseInputMove = 0x0001;
    private const uint MouseInputDown = 0x0002;
    private const uint MouseInputUp = 0x0004;
    private const uint Absolute = 0x8000;

    [StructLayout(LayoutKind.Sequential)]
    private struct InputPacket
    {
        internal uint Type;
        internal MouseInputPacket Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInputPacket
    {
        internal int X, Y;
        internal uint MouseData, Flags, Time;
        internal nuint ExtraInfo;

        internal static MouseInputPacket Move(int x, int y) => new() { X = x, Y = y, Flags = MouseInputMove | Absolute };
        internal static MouseInputPacket Button(uint flags) => new() { Flags = flags };
    }

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, MouseInputPacket[] inputs, int size);

    private static Point Center(Rect bounds) => new(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);

    internal static bool IsRecoverableAccessibilityFailure(Exception exception) => exception is COMException
        or ArgumentException or NotImplementedException or UnauthorizedAccessException or InvalidCastException
        or InvalidOperationException or InvalidComObjectException;

    private static readonly string[] SystemStatusKeywords =
    {
        "扬声器", "音量", "静音",
        "网络", "wlan", "wi-fi", "wifi", "无线", "以太网", "home-5g",
        "电池", "电源", "充电",
        "蓝牙", "bluetooth",
        "飞行模式", "飞行",
        "输入法", "语言",
        "操作中心", "通知",
    };

    private static bool IsSystemStatusIcon(string lowerName) =>
        SystemStatusKeywords.Any(kw => lowerName.Contains(kw, StringComparison.Ordinal));

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        internal int Left, Top, Right, Bottom;

        internal bool Contains(Point point) => point.X >= Left && point.X < Right && point.Y >= Top && point.Y < Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out WindowRect bounds);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendMessageTimeoutW(nint window, uint message, nint wParam, nint lParam,
        uint flags, uint timeoutMs, out nint result);

    [DllImport("oleacc.dll", EntryPoint = "AccessibleObjectFromWindow")]
    private static extern int GetAccessibleClient(nint window, uint objectId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible? accessible);

    [DllImport("BingLan.TrayContextNative.dll", ExactSpelling = true)]
    private static extern int BingLanTrayShowAccessibleContextMenu(nint accessible, nint inputSite,
        uint expectedExplorerPid, SafeWaitHandle cancellationHandle);
}

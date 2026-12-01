using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BingLan.App.Tray;

internal readonly record struct TrayIdentity(uint ExplorerProcessId, string RuntimeId);
internal sealed record TrayEntry(string Key, string Name, string Source, uint ExplorerProcessId,
    AutomationElement? Element, TrayRegisteredIcon? Registration = null, TrayRegisteredIcon? ArtworkRegistration = null,
    uint ProcessId = 0, TrayNativeShell.NativeIconInfo? Native = null)
{
    internal TrayIdentity Identity => new(ExplorerProcessId, Key);
}
internal sealed record TrayPanelEntry(TrayIdentity Identity, string Name, string Source,
    BitmapSource? Thumbnail, TrayActivationOwner? ActivationOwner = null, string? LegacyName = null);
internal sealed record ProbeNode(string Name, string Id, string Class, string Type, bool Offscreen, bool Enabled, string[] Patterns);
internal sealed record ChildReport(string Handle, string Class, bool Visible, string[] RawFirstChildren, int? AccessibleChildren, string? Error);
internal sealed record SurfaceReport(string Source, int ProcessId, string Class, ProbeNode[] Nodes, ChildReport[] Windows, string? Error);
internal sealed record TrayReport(string Windows, int SessionId, bool Interactive, SurfaceReport[] Surfaces, int Actionable, string Limitation);
internal sealed record TrayRead(TrayReport Report, TrayEntry[] Entries, uint ExplorerProcessId);
internal sealed record TraySnapshot(uint ExplorerProcessId, TrayPanelEntry[] Entries, bool HasReadableOverflow = false,
    bool HasOverflowReadError = false, string[]? UnmatchedRegisteredKeys = null, bool HasLimitedLegacySource = false);

internal sealed class TraySnapshotCache(Func<uint> readExplorerProcessId, Func<TraySnapshot?> readSnapshot)
{
    private readonly object _gate = new();
    private Task<TraySnapshot?>? _read;
    private TraySnapshot? _cached;

    internal TrayPanelEntry[]? CachedSnapshot
    {
        get
        {
            lock (_gate) return ReadCurrentCache()?.Entries;
        }
    }

    internal Task<TraySnapshot?> ReadAsync(bool refresh)
    {
        lock (_gate)
        {
            // Provider calls cannot be interrupted. A canceled waiter must keep joining
            // the same worker until it returns, including across an Explorer restart.
            if (_read is { IsCompleted: false }) return _read;
            var cached = ReadCurrentCache();
            if (!refresh && cached is not null && _read is { IsCompletedSuccessfully: true }
                && _read.Result is not null) return _read;
            return _read = Task.Run<TraySnapshot?>(() =>
            {
                var snapshot = readSnapshot();
                lock (_gate)
                {
                    ReadCurrentCache();
                    if (snapshot is null || snapshot.ExplorerProcessId == 0
                        || snapshot.ExplorerProcessId != readExplorerProcessId()) return null;
                    _cached = snapshot;
                    return snapshot;
                }
            });
        }
    }

    private TraySnapshot? ReadCurrentCache()
    {
        if (_cached is not null && _cached.ExplorerProcessId != readExplorerProcessId()) _cached = null;
        return _cached;
    }
}

internal static class TrayReader
{
    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(8);
    private const int MaximumSnapshotEntries = 128;
    private const int MaximumThumbnailDimension = 64;
    private static readonly TraySnapshotCache SnapshotCache = new(ReadExplorerProcessId, ReadSnapshot);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<TrayIdentity, (string Name, BitmapSource Artwork)> LastNativeArtwork = new();
    private static (long Ticks, TrayEntry[] Entries)? _invokeReadCache;
    private static int _invoking;

    internal static TrayPanelEntry[]? CachedSnapshot => SnapshotCache.CachedSnapshot;

    internal static async Task<TrayPanelEntry[]?> WarmSnapshotAsync() =>
        (await SnapshotCache.ReadAsync(refresh: false).ConfigureAwait(false))?.Entries;

    internal static async Task<TrayPanelEntry[]?> RefreshSnapshotAsync() =>
        (await ReadSnapshotAsync().ConfigureAwait(false))?.Entries;

    internal static Task<TraySnapshot?> ReadSnapshotAsync() => SnapshotCache.ReadAsync(refresh: true);

    internal static async Task PrimeNativeArtworkAsync()
    {
        // Call while Explorer still paints the bar. Full-hide makes the tray toolbar
        // SW_HIDE, and PrintWindow has no surface to render then, so every icon read
        // afterwards would fall back to guessed artwork.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(150).ConfigureAwait(false);
            try
            {
                // A just-shown bar can have no composed surface for the first frame.
                await ReadSnapshotAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
            if (!LastNativeArtwork.IsEmpty) return;
        }
    }

    private static TraySnapshot? ReadSnapshot()
    {
        try
        {
            var read = Read();
            var entries = SelectSnapshotEntries(read);
            if (entries is null) return null;
            var previous = CachedSnapshot?.ToDictionary(entry => entry.Identity);
            var artworkLoad = TrayIconArtwork.LoadWithDiagnostics(entries);
            var pictures = artworkLoad.Artworks;
            var snapshot = new TrayPanelEntry[entries.Length];
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                pictures.TryGetValue(entry.Key, out var artwork);
                var native = entry.Registration?.NativeArtwork ?? entry.Native?.Artwork;
                var image = native ?? artwork?.Image;
                var caption = artwork;
                if (native is not null)
                {
                    RememberNativeArtwork(entry.Identity, entry.Registration?.LegacyName ?? entry.Name, native);
                }
                else if (entry.Registration is { IsVerifiedLegacy: true } legacy
                    && LastNativeArtwork.TryGetValue(entry.Identity, out var remembered)
                    && string.Equals(remembered.Name, legacy.LegacyName, StringComparison.Ordinal))
                {
                    // Explorer could not paint the toolbar in this read (the full-hide bar is
                    // SW_HIDE, which has no composing surface). Keep the last native icon, but
                    // only while the same toolbar slot still names the same icon.
                    image = remembered.Artwork;
                    caption = new TrayIconArtwork.Artwork(entry.Name, remembered.Artwork, artwork?.ActivationOwner);
                }
                BitmapSource? thumbnail = null;
                if (image is not null)
                {
                    var oldThumbnail = previous?.GetValueOrDefault(entry.Identity)?.Thumbnail;
                    thumbnail = CreateThumbnail(image, oldThumbnail);
                }
                var displayName = entry.Native is not null ? entry.Name : (caption?.Name ?? entry.Name);
                snapshot[i] = new TrayPanelEntry(entry.Identity, displayName, entry.Source, thumbnail,
                    caption?.ActivationOwner, entry.Registration?.LegacyName);
            }
            var overflow = read.Report.Surfaces.Where(surface => surface.Source == "existing-overflow"
                && surface.ProcessId == read.ExplorerProcessId).ToArray();
            var hasReadError = overflow.Any(surface => surface.Error is not null);
            var isReadable = BingLan.Core.TopBar.TrayOverflowBootstrapRules.IsOverflowReadable(overflow.Length > 0, hasReadError);
            return new TraySnapshot(read.ExplorerProcessId, snapshot, isReadable, hasReadError,
                artworkLoad.UnmatchedRegisteredKeys, read.Report.Surfaces.Any(surface => surface.Class == "MSAA"));
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException
            or COMException or ArgumentException or NotSupportedException or System.IO.IOException)
        {
            return null;
        }
    }

    internal static TrayEntry[]? SelectSnapshotEntries(TrayRead read)
    {
        if (read.ExplorerProcessId == 0 || read.Entries.Any(entry => entry.ExplorerProcessId != read.ExplorerProcessId)) return null;
        // Every published identity must come from this read. A partial provider
        // failure must not revive entries whose identities are no longer present.
        var entries = read.Entries.OrderBy(entry => entry.Source == "taskbar" ? 0 : 1).Take(MaximumSnapshotEntries).ToArray();
        if (entries.Length > 0) return entries;
        var surfaces = read.Report.Surfaces.Where(surface => surface.ProcessId == read.ExplorerProcessId).ToArray();
        // Empty is authoritative only after the primary taskbar and all discovered
        // sources were read successfully. A failed MSAA fallback cannot prove empty.
        return surfaces.Any(surface => surface.Class == "Shell_TrayWnd" && surface.Error is null)
            && surfaces.All(surface => surface.Error is null) ? [] : null;
    }

    private static void RememberNativeArtwork(TrayIdentity identity, string name, BitmapSource artwork)
    {
        if (LastNativeArtwork.Count > MaximumSnapshotEntries * 2) LastNativeArtwork.Clear();
        LastNativeArtwork[identity] = (name, artwork);
    }

    private static BitmapSource CreateThumbnail(BitmapSource image, BitmapSource? previous)
    {
        var scale = Math.Min(1, (double)MaximumThumbnailDimension / Math.Max(image.PixelWidth, image.PixelHeight));
        var resized = scale < 1 ? new TransformedBitmap(image, new ScaleTransform(scale, scale)) : image;
        var converted = new FormatConvertedBitmap(resized, PixelFormats.Pbgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        if (previous is not null && previous.PixelWidth == converted.PixelWidth && previous.PixelHeight == converted.PixelHeight)
        {
            var previousPixels = new byte[pixels.Length];
            previous.CopyPixels(previousPixels, stride, 0);
            if (pixels.AsSpan().SequenceEqual(previousPixels)) return previous;
        }

        // Copy the thumbnail so the frozen bitmap does not retain a decoder or the full-size artwork.
        var thumbnail = BitmapSource.Create(converted.PixelWidth, converted.PixelHeight, 96, 96,
            PixelFormats.Pbgra32, null, pixels, stride);
        thumbnail.Freeze();
        return thumbnail;
    }

    internal static TrayRead Read(bool diagnostics = false)
    {
        var dpi = TrayIconArtwork.SetThreadDpiAwarenessContext(-4);
        try { return ReadAtPhysicalDpi(diagnostics); }
        finally { if (dpi != 0) TrayIconArtwork.SetThreadDpiAwarenessContext(dpi); }
    }

    private static TrayRead ReadAtPhysicalDpi(bool diagnostics)
    {
        var reports = new List<SurfaceReport>();
        var entries = new List<TrayEntry>();

        var logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log");
        void Log(string msg)
        {
            try { System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}"); } catch { }
        }
        Log($"=== TrayReader.Read 开始 (diagnostics={diagnostics}) ===");

        // ===== 原作者 Win11 精确匹配条件 =====
        // Win10 上这个条件返回 0，然后会自动 fallback 到 MSAA TrayAccessibleIcons
        var condition = diagnostics
            ? System.Windows.Automation.Condition.TrueCondition
            : new PropertyCondition(AutomationElement.AutomationIdProperty, "NotifyItemIcon");

        var tray = Native.FindWindowW("Shell_TrayWnd", null);
        Native.GetWindowThreadProcessId(tray, out var shellPid);
        Log($"Shell_TrayWnd=0x{tray:X8} ExplorerPID={shellPid}");

        var surfaces = new List<nint>();
        Native.EnumWindows((window, parameter) =>
        {
            var className = Native.ClassName(window);
            if (className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow") surfaces.Add(window);
            return true;
        }, 0);
        if (tray != 0 && !surfaces.Contains(tray)) surfaces.Add(tray);

        foreach (var window in surfaces)
        {
            var className = Native.ClassName(window);
            Native.GetWindowThreadProcessId(window, out var pid);
            if (pid != shellPid || pid == 0) continue;
            var source = className.Contains("Overflow", StringComparison.Ordinal) ? "existing-overflow" : "taskbar";
            var allowDisabledTaskbar = source == "taskbar" && !BingLan.App.Interop.DockNativeMethods.IsWindowEnabled(window);
            var windows = new List<ChildReport>();
            var children = GetShellChildren(window, shellPid);
            if (diagnostics)
            {
                windows.Add(ReadWindow(window));
                windows.AddRange(children.Select(ReadWindow));
            }
            var nodes = new List<ProbeNode>();
            var seen = new HashSet<string>();
            var reported = diagnostics ? new HashSet<string>() : null;
            string? error = null;
            foreach (var rootHandle in GetAutomationRoots(window, children))
            {
                try
                {
                    var root = AutomationElement.FromHandle(rootHandle);
                    var descendants = root.FindAll(TreeScope.Descendants, condition);
                    Log($"  surface={source} ClassName={className} FindAll({(diagnostics ? "TrueCondition" : "NotifyItemIcon")}) 结果={descendants.Count}");

                    for (var i = 0; i < Math.Min(descendants.Count, 512); i++)
                    {
                        try
                        {
                            var element = descendants[i];
                            var runtimeId = element.GetRuntimeId();
                            if (runtimeId.Length is < 1 or > 64) continue;
                            var key = string.Join(".", runtimeId);
                            if (seen.Contains(key)) continue;
                            var current = element.Current;
                            if (reported is not null && !reported.Contains(key))
                            {
                                var patterns = element.GetSupportedPatterns().Select(p => p.ProgrammaticName).ToArray();
                                nodes.Add(new ProbeNode(current.Name, current.AutomationId, current.ClassName, current.ControlType.ProgrammaticName,
                                    current.IsOffscreen, current.IsEnabled, patterns));
                                reported.Add(key);
                            }
                            // ===== 原作者精确过滤 =====
                            // Win11 上 Tray 图标的 AutomationId="NotifyItemIcon"
                            // 且 ClassName 为 "SystemTray.NotifyIconView" 或 "SystemTray.NormalButton"
                            // Win10 上 UIA 完全不匹配，返回 0，自动走 MSAA fallback
                            if (current.ProcessId != shellPid
                                || current.AutomationId != "NotifyItemIcon"
                                || current.ClassName is not ("SystemTray.NotifyIconView" or "SystemTray.NormalButton")) continue;
                            var canInvoke = element.TryGetCurrentPattern(InvokePattern.Pattern, out _);
                            if (!canInvoke || (!current.IsEnabled && !allowDisabledTaskbar)) continue;
                            if (entries.Any(e => e.Key == key)) continue;
                            var name = current.Name;
                            if (name.Length > 4096) name = name[..4096];
                            Log($"  ☑ UIA 匹配: source={source} name=\"{name}\" cn=\"{current.ClassName}\"");
                            entries.Add(new TrayEntry(key, name, source, shellPid, element));
                            seen.Add(key);
                        }
                        catch (Exception exception) when (IsAccessibilityFailure(exception)) { error = exception.Message; }
                    }
                }
                catch (Exception exception) when (IsAccessibilityFailure(exception)) { error = exception.Message; }
            }
            reports.Add(new SurfaceReport(source, (int)pid, className, nodes.ToArray(), windows.ToArray(), error));
        }
        Log($"  UIA 总条目数: {entries.Count}");

        // ===== NotifyIconOverflowWindow 兜底（Win10 上 MSAA 完全读不到 overflow 里的图标！）=====
        // Win10 的 NotifyIconOverflowWindow 里是普通 UIA Button，不是 ToolbarWindow32
        // 所以即使 HasLegacyToolbar=true（taskbar 常显区有 ToolbarWindow32），
        // overflow 里的图标还是要靠 UIA 宽松条件读
        var overflowWindow = Native.FindWindowW("NotifyIconOverflowWindow", null);
        if (overflowWindow != 0 && Native.GetWindowThreadProcessId(overflowWindow, out var overflowPid) != 0
            && overflowPid == shellPid && !diagnostics)
        {
            try
            {
                var overflowRoot = AutomationElement.FromHandle(overflowWindow);
                if (overflowRoot is not null)
                {
                    var overflowBtns = overflowRoot.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                    Log($"  overflow UIA Button 宽松查找(直接 FromHandle): {overflowBtns.Count} 条");
                    for (var i = 0; i < Math.Min(overflowBtns.Count, 512); i++)
                    {
                        try
                        {
                            var el = overflowBtns[i];
                            var rtId = el.GetRuntimeId();
                            if (rtId.Length is < 1 or > 64) continue;
                            var k = string.Join(".", rtId);
                            if (entries.Any(e => e.Key == k)) continue;
                            var cur = el.Current;
                            if (cur.ProcessId != shellPid) continue;
                            if (!el.TryGetCurrentPattern(InvokePattern.Pattern, out _)) continue;
                            var nm = (cur.Name ?? "").Trim();
                            if (nm.Length == 0) continue; // 排除 overflow 里的占位空 Button
                            if (nm.Length > 4096) nm = nm[..4096];
                            Log($"  ☑ overflow UIA 添加: name=\"{nm}\"");
                            entries.Add(new TrayEntry(k, nm, "existing-overflow", shellPid, el));
                        }
                        catch (Exception exception) when (IsAccessibilityFailure(exception)) { }
                    }
                }
                else Log($"  overflow FromHandle 返回 null");
            }
            catch (Exception ex) { Log($"  overflow 异常: {ex.Message}"); }
        }

        // ===== Win10 原生权威数据源：TB_GETBUTTON 读 Explorer 的 TRAYDATA =====
        // 拿到每个图标真实的 hWnd/uID/uCallbackMessage/hIcon/szTip，完全对应 Win10 原生托盘。
        // 读取成功时完全替代 MSAA + 自托管（跳过它们能省 ~800ms 的 ReadLegacy）；
        // Win11 22H2+ TB_GETBUTTON 被禁 → 返回空 → 原 MSAA pipeline 不变。
        var nativeIcons = TrayNativeShell.ReadAll(shellPid);
        var nativeAuthoritative = nativeIcons.Count > 0 && !diagnostics;
        if (nativeAuthoritative)
        {
            Log($"  Native TB_GETBUTTON: {nativeIcons.Count} 条 → 跳过 MSAA/自托管读取");
            foreach (var icon in nativeIcons)
            {
                entries.Add(new TrayEntry($"nativeshell.{icon.Hwnd:X}.{icon.Uid}", icon.Name, icon.Source,
                    shellPid, null, ProcessId: icon.Pid, Native: icon));
            }
        }
        else if (tray != 0 && TrayAccessibleIcons.HasLegacyToolbar(tray, shellPid))
        {
            Log($"HasLegacyToolbar=true → 走 ReadLegacy");
            var legacy = TrayAccessibleIcons.ReadLegacy(tray, shellPid, out var accessibleFailed);
            Log($"MSAA ReadLegacy: {legacy.Length} entries failed={accessibleFailed}");
            entries.AddRange(legacy);
            reports.Add(new SurfaceReport("taskbar", (int)shellPid, "MSAA", [], [],
                accessibleFailed ? "Some legacy tray buttons could not be read." : null));
        }
        else if (tray != 0 && !entries.Any(entry => entry.Source == "taskbar"))
        {
            Log($"HasLegacyToolbar=false 且 UIA taskbar 条目为 0 → 走 MSAA TrayAccessibleIcons.Read");
            var msaa = TrayAccessibleIcons.Read(tray, shellPid, out var accessibleFailed);
            Log($"MSAA TrayAccessibleIcons.Read: {msaa.Length} entries failed={accessibleFailed}");
            entries.AddRange(msaa);
            if (accessibleFailed)
                reports.Add(new SurfaceReport("taskbar", (int)shellPid, "MSAA", [], [], "Registered tray buttons could not be read."));
        }
        else
        {
            Log($"UIA 已有 {entries.Count} 条目，跳过 MSAA fallback");
        }

        if (!nativeAuthoritative)
        {
            // ===== Win10 overflow 自托管 tray 隐藏窗口 =====
            // 自托管应用（Electron/Chrome/Qt/360/Huawei等）注册 overflow 图标时，
            // 会创建自己的隐藏消息窗口（如 Chrome_StatusTrayWindow、QTrayIconMessageWindow），
            // 这些窗口不属于 Explorer 进程，Explorer 也不会把它们挂到 ToolbarWindow32 上。
            // 枚举这些窗口 → 拿 PID → 排除 Explorer 进程 → ResolveRunningIcon 提取原生图标。
            var selfHostedEntries = CollectSelfHostedOverflowIcons(shellPid, entries);
            if (selfHostedEntries.Count > 0)
            {
                Log($"  SelfHosted overflow: {selfHostedEntries.Count} 条");
                entries.AddRange(selfHostedEntries);
            }
        }

        var merged = TrayReader.MergeProviderEntries(entries);
        Log($"=== TrayReader.Read 完成 merged={merged.Length} ===");
        return new TrayRead(new TrayReport(Environment.OSVersion.Version.ToString(), System.Diagnostics.Process.GetCurrentProcess().SessionId, Environment.UserInteractive, reports.ToArray(), merged.Length,
            "Actions require live buttons from the current Explorer process. Overflow icons require an existing accessibility surface."), merged, shellPid);
    }

    // 参考 MacDock TrayBridge.IsUsefulTrayButton + IsSystemNoiseProcess
    private static readonly HashSet<string> TrayNoiseButtonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "通知 V 形", "Notification Chevron", "Show Hidden Icons", "显示隐藏的图标",
    };
    private static bool IsUsefulTrayButton(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        return !TrayNoiseButtonNames.Contains(name);
    }

    /// <summary>
    /// 参考 MacDock TrayBridge.EnumerateBackgroundApps()，读取注册表 HKCU\Control Panel\NotifyIconSettings
    /// 这个注册表路径是 Win10/11 存储所有已注册托盘应用的原生位置。
    /// </summary>
    internal static List<(string ExePath, string Tooltip)> ReadRegisteredNotifyApps()
    {
        var result = new List<(string, string)>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (key is null) return result;
            foreach (var subKeyName in key.GetSubKeyNames())
            {
                try
                {
                    using var subKey = key.OpenSubKey(subKeyName);
                    if (subKey is null) continue;
                    var exePath = subKey.GetValue("ExecutablePath") as string ?? string.Empty;
                    var tooltip = subKey.GetValue("InitialTooltip") as string ?? string.Empty;
                    if (!string.IsNullOrEmpty(exePath))
                    {
                        // 展开环境变量，处理 KnownFolder GUID 前缀
                        exePath = NormalizeNotifyExecutablePath(exePath);
                        if (!string.IsNullOrEmpty(exePath))
                            result.Add((exePath, tooltip));
                    }
                }
                catch { /* 跳过单个键错误 */ }
            }
        }
        catch { /* 注册表不可访问时静默失败 */ }
        return result;
    }

    private static string NormalizeNotifyExecutablePath(string raw)
    {
        // 展开 %ENV% 环境变量
        var expanded = Environment.ExpandEnvironmentVariables(raw);
        // 处理 KnownFolder GUID 前缀：{F38BF404-...}\explorer.exe
        if (!string.IsNullOrEmpty(expanded) && expanded[0] == '{')
        {
            var close = expanded.IndexOf('}');
            if (close > 0)
            {
                var guidStr = expanded.Substring(0, close + 1);
                var rest = expanded.Substring(close + 1);
                try
                {
                    if (new Guid(guidStr) is { } guid)
                    {
                        var knownFolder = Interop.KnownFolders.GetPath(guid);
                        if (!string.IsNullOrEmpty(knownFolder))
                            return knownFolder + rest;
                    }
                }
                catch { /* GUID 解析失败，原样返回 */ }
            }
        }
        return expanded;
    }

    internal static TrayEntry[] MergeProviderEntries(IEnumerable<TrayEntry> entries)
    {
        var logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log");
        void Log(string msg)
        {
            try { System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] [Merge] {msg}{Environment.NewLine}"); } catch { }
        }

        var list = entries.ToList();
        Log($"Merge 输入: {list.Count} 条");
        foreach (var e in list) Log($"  IN: Key=\"{e.Key}\" Name=\"{e.Name}\" Source=\"{e.Source}\" Reg={e.Registration is not null}");

        // ===== 只按 Key 精确去重，不做 bounds/name 模糊匹配 =====
        // 原来的 MatchBounds + LegacyAndUiaReferToSameButton 会误合并不同条目
        // 用户明确要求"不合并"，直接保留所有 Key 不同的条目
        var seen = new HashSet<string>();
        var result = new List<TrayEntry>();
        foreach (var entry in list)
        {
            if (seen.Add(entry.Key))
            {
                result.Add(entry);
                Log($"  KEEP: Key=\"{entry.Key}\" Name=\"{entry.Name}\"");
            }
            else
            {
                Log($"  SKIP_DUP_KEY: Key=\"{entry.Key}\" Name=\"{entry.Name}\"");
            }
        }
        Log($"Merge 输出: {result.Count} 条");
        return result.ToArray();
    }

    internal static bool LegacyAndUiaReferToSameButton(TrayEntry legacy, TrayEntry uia, Rect? uiaBounds) =>
        legacy.Source == "taskbar" && uia.Source == "taskbar"
        && legacy.Registration is { IsVerifiedLegacy: true } && uia.Registration is null
        && string.Equals(legacy.Name, uia.Name, StringComparison.Ordinal)
        && TrayIconArtwork.ReadBounds(legacy) is { } legacyBounds
        && uiaBounds is { } bounds && TrayIconArtwork.MatchBounds(legacyBounds, bounds);

    internal static IEnumerable<nint> GetAutomationRoots(nint window, uint explorerProcessId) =>
        GetAutomationRoots(window, GetShellChildren(window, explorerProcessId));

    private static IEnumerable<nint> GetAutomationRoots(nint window, IEnumerable<nint> children)
    {
        yield return window;
        foreach (var child in children)
            if (Native.ClassName(child) == "Windows.UI.Input.InputSite.WindowClass") yield return child;
    }

    private static List<nint> GetShellChildren(nint window, uint explorerProcessId)
    {
        var children = new List<nint>();
        Native.EnumChildWindows(window, (child, _) =>
        {
            Native.GetWindowThreadProcessId(child, out var childPid);
            if (childPid == explorerProcessId) children.Add(child);
            return children.Count < 32;
        }, 0);
        return children;
    }

    private static ChildReport ReadWindow(nint window)
    {
        var children = new List<string>();
        int? accessibleCount = null;
        string? error = null;
        try
        {
            var root = AutomationElement.FromHandle(window);
            var walker = TreeWalker.RawViewWalker;
            var child = walker.GetFirstChild(root);
            while (child is not null && children.Count < 32)
            {
                var current = child.Current;
                children.Add($"{current.ClassName}|{current.AutomationId}|{current.Name}");
                child = walker.GetNextSibling(child);
            }
            var iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71");
            var hr = Native.AccessibleObjectFromWindow(window, 0xFFFFFFFC, ref iid, out var accessible);
            if (hr == 0 && accessible is IAccessibleDispatch dispatch)
            {
                accessibleCount = dispatch.ChildCount;
                Marshal.ReleaseComObject(accessible);
            }
            else error = $"MSAA HRESULT=0x{hr:X8}";
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            error = exception.Message;
        }
        return new ChildReport($"0x{window:X}", Native.ClassName(window), Native.IsWindowVisible(window), children.ToArray(), accessibleCount, error);
    }

    internal static Task<string> InvokeAsync(
        TrayIdentity identity,
        bool contextMenu = false,
        CancellationToken cancellation = default,
        Func<TrayActivationOwner, CancellationToken, Task<bool?>>? activateApp = null,
        TrayPanelEntry? displayedEntry = null,
        TrayMenuAnchor? menuAnchor = null,
        bool doubleClick = false)
        => RunActionAsync(async token =>
        {
            TrayContextMenuPlacement.CancelPending();
            try
            {
                if (token.IsCancellationRequested || !IsCurrentExplorer(identity.ExplorerProcessId)) return "element-unavailable";
                // 短缓存：点击时无需每次全量重读（跨进程 TB/UIA/MSAA 读一轮要几百毫秒）
                var now = Environment.TickCount64;
                if (_invokeReadCache is not { Ticks: var cachedTicks } || now - cachedTicks > 1000
                    || _invokeReadCache.Value.Entries.All(entry => entry.Identity != identity))
                {
                    _invokeReadCache = (now, Read().Entries);
                }
                var currentEntries = _invokeReadCache.Value.Entries;
                var fresh = currentEntries.SingleOrDefault(entry => entry.Identity == identity);
                if (fresh is null || token.IsCancellationRequested) return "element-unavailable";
                if (fresh.Registration is { IsVerifiedLegacy: true } legacy
                    && (displayedEntry?.LegacyName is not { } displayedName
                        || !string.Equals(displayedName, legacy.LegacyName, StringComparison.Ordinal)))
                    return "legacy-unavailable";
                var element = fresh.Element;
                int[]? runtimeId = null;
                try { var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log"); System.IO.File.AppendAllText(lp, $"[Invoke] key={fresh.Key} source={fresh.Source} name={fresh.Name} hasReg={fresh.Registration != null} hasElem={element != null} pid={fresh.ProcessId} ctxMenu={contextMenu}{Environment.NewLine}"); } catch { }
                if (element is not null)
                {
                    runtimeId = element.GetRuntimeId();
                    if (element.Current.ProcessId != identity.ExplorerProcessId || string.Join(".", runtimeId) != identity.RuntimeId)
                        return "element-unavailable";
                }
                if (contextMenu)
                {
                    var contextOwner = menuAnchor.HasValue ? TrayIconArtwork.ResolveContextMenuOwner(fresh, displayedEntry, currentEntries) : null;
                    return await TrayContextMenuPlacement.InvokeAsync(contextOwner, menuAnchor, () =>
                    {
                        if (token.IsCancellationRequested) return "cancelled-before-context";
                        // ===== Win10 原生折叠区搬运：展开原生折叠区让用户亲手点击（唯一 100% 原生派发）=====
                        if (fresh.Native is { } nativeRight)
                        {
                            TrayNativeShell.OpenNativeFlyover(nativeRight, fallbackContextMenu: true);
                            return "context-posted";
                        }
                        if (fresh.Registration is { } accessibleRegistration)
                            return TrayAccessibleIcons.Invoke(accessibleRegistration, identity.ExplorerProcessId, contextMenu: true, token);
                        // ===== selfhosted 右键：跟 Win10 原生一样发 WM_RBUTTONDOWN + WM_RBUTTONUP =====
                        if (fresh.ProcessId > 0)
                        {
                            var hwnd = Native.FindSelfHostedTrayWindow(fresh.ProcessId);
                            try { var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log"); System.IO.File.AppendAllText(lp, $"[PostMsg] rightClick pid={fresh.ProcessId} hwnd=0x{hwnd:X}{Environment.NewLine}"); } catch { }
                            if (hwnd != 0)
                            {
                                Native.SetForegroundWindow(hwnd);
                                Native.PostMessage(hwnd, Native.WM_RBUTTONDOWN, (nint)Native.MK_RBUTTON, 0);
                                Native.PostMessage(hwnd, Native.WM_RBUTTONUP, 0, 0);
                                return "context-posted";
                            }
                            return "selfhosted-window-not-found";
                        }
                        if (runtimeId is null) return "element-unavailable";
                        var cancellationHandle = token.WaitHandle.SafeWaitHandle;
                        if (token.IsCancellationRequested) return "cancelled-before-context";
                        var result = Native.BingLanTrayShowContextMenu(runtimeId, runtimeId.Length, identity.ExplorerProcessId, cancellationHandle);
                        return result >= 0 ? "context-requested" : $"context-error-0x{result:X8}";
                    }, token);
                }

                // ===== Win10 原生折叠区搬运：展开原生折叠区让用户亲手点击 =====
                if (fresh.Native is { } nativeLeft)
                {
                    TrayNativeShell.OpenNativeFlyover(nativeLeft, fallbackContextMenu: false);
                    return "invoked";
                }

                // ===== selfhosted 左键：跟 Win10 原生一样发 WM_LBUTTONDOWN + WM_LBUTTONUP =====
                if (fresh.ProcessId > 0 && element is null && fresh.Registration is null)
                {
                    var hwnd = Native.FindSelfHostedTrayWindow(fresh.ProcessId);
                    try { var lp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "binglan_tray.log"); System.IO.File.AppendAllText(lp, $"[PostMsg] leftClick pid={fresh.ProcessId} hwnd=0x{hwnd:X}{Environment.NewLine}"); } catch { }
                    if (hwnd != 0)
                    {
                        Native.SetForegroundWindow(hwnd);
                        Native.PostMessage(hwnd, Native.WM_LBUTTONDOWN, 1, 0);
                        Native.PostMessage(hwnd, Native.WM_LBUTTONUP, 0, 0);
                        return "activated-selfhosted";
                    }
                }

                // ===== 原来的 activateApp + Registration 左键路径 =====
                if (activateApp is not null && displayedEntry is not null
                    && TrayAccessibleIcons.GetSystemPanelKind(fresh.Name) == TraySystemPanelKind.None
                    && TrayIconArtwork.VerifyActivationOwner(displayedEntry, fresh) is { } owner)
                {
                    if (!IsCurrentExplorer(identity.ExplorerProcessId) || token.IsCancellationRequested)
                        return "cancelled-before-invoke";
                    var activated = await activateApp(owner, token);
                    if (activated.HasValue) return activated.Value ? "invoked" : "activation-failed";
                }
                if (token.IsCancellationRequested) return "cancelled-before-invoke";
                if (fresh.Registration is { } registration)
                    return TrayAccessibleIcons.Invoke(registration, identity.ExplorerProcessId, contextMenu: false, token);

                // ===== 原来的 element UIA InvokePattern 路径 =====
                var systemPanel = TrayAccessibleIcons.GetSystemPanelKind(fresh.Name);
                if (element is null) return systemPanel == TraySystemPanelKind.None ? "invoke-unavailable" : "element-unavailable";
                if (!element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) || pattern is not InvokePattern invoke)
                    return systemPanel == TraySystemPanelKind.None ? "invoke-unavailable"
                        : DispatchFreshSystemRectangle(element, identity.ExplorerProcessId, token);
                // After discovery, check the shell again before dispatching the action.
                if (!IsCurrentExplorer(identity.ExplorerProcessId) || token.IsCancellationRequested) return "cancelled-before-invoke";
                try
                {
                    invoke.Invoke();
                    return "invoked";
                }
                catch (Exception exception) when (systemPanel != TraySystemPanelKind.None && IsAccessibilityFailure(exception))
                {
                    // The runtime ID and process were checked above. Re-read the rectangle
                    // from that same live element rather than reusing a captured thumbnail.
                    return DispatchFreshSystemRectangle(element, identity.ExplorerProcessId, token);
                }
            }
            catch (ElementNotEnabledException)
            {
                return "invoke-unavailable";
            }
            catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException or COMException
                or DllNotFoundException or EntryPointNotFoundException)
            {
                return exception.GetType().Name;
            }
        }, cancellation, OperationTimeout);

    private static string DispatchFreshSystemRectangle(AutomationElement element, uint explorerPid, CancellationToken cancellation)
    {
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var current = element.Current;
            if (current.ProcessId != explorerPid || current.Name is not ("网络" or "Network" or "音量" or "Volume"))
                return "element-unavailable";
            return TrayAccessibleIcons.DispatchSystemButton(current.BoundingRectangle, explorerPid, cancellation);
        }
        catch (Exception exception) when (IsAccessibilityFailure(exception)) { return exception.GetType().Name; }
    }

    internal static Task<string> RunActionAsync(
        Func<CancellationToken, Task<string>> action, CancellationToken cancellation, TimeSpan timeout)
    {
        if (Interlocked.CompareExchange(ref _invoking, 1, 0) != 0) return Task.FromResult("action-in-progress");
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        lifetime.CancelAfter(timeout);
        var token = lifetime.Token;
        var work = Task.Run(async () =>
        {
            try { return await action(token); }
            finally { Volatile.Write(ref _invoking, 0); }
        });
        var wait = work.WaitAsync(token);
        _ = work.ContinueWith(completed =>
        {
            // The worker may still need the cancellation handle after the panel stops waiting.
            _ = completed.Exception;
            lifetime.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return wait;
    }

    private static bool IsAccessibilityFailure(Exception exception) =>
        exception is ElementNotAvailableException || TrayAccessibleIcons.IsRecoverableAccessibilityFailure(exception);

    private static bool IsCurrentExplorer(uint expectedProcessId) =>
        expectedProcessId != 0 && ReadExplorerProcessId() == expectedProcessId;

    /// <summary>自托管 tray 窗口类名（全部是应用进程自己创建的隐藏消息窗口）</summary>
    private static readonly HashSet<string> SelfHostedTrayWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        // Electron
        "Electron_NotifyIconHostWindow", "Electron_SystemPreferencesHostWindow",
        // Chromium-based (Chrome, Edge, 千问, Steam)
        "Chrome_StatusTrayWindow", "Chrome_TaskbarButtonWindow",
        // Qt
        "QTrayIconMessageWindowClass", "Qt51514WxTrayIconMessageWindowClass",
        "Qt51515TrayIconMessageWindowClass", "Qt51516TrayIconMessageWindowClass",
        "Qt51517TrayIconMessageWindowClass", "Qt51518TrayIconMessageWindowClass",
        "Qt690QWindowIcon", "Qt51514QWindowIcon", "Qt5QWindowIcon", "Qt5QWindowTool",
        // 360
        "LiveUpd360C", "360SafeTrayClass",
        // 华为
        "FlowTray_FloatWindow",
        // 其他
        "tray_icon_app", "TrayIconWClass", "vmware-tray Main UI Window",
        "HRNETFLOWTRAY", "HRUSBTRAY", "HR_TRAY_POPUPMGR", "HRMAINTRAY",
        "AhaElectron_MessageWindow",
    };

    /// <summary>窗口标题/类名里包含这些关键词就跳过（系统窗口或 BingLan 自己）</summary>
    private static readonly HashSet<string> OverflowSkipClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow",
        "ToolbarWindow32", "Button", "Static", "#32770", "SysListView32",
        "BingLan", "SystemTray", "BluetoothNotificationAreaIconWindowClass",
        "TopLevelWindowForOverflowXamlIsland", "RealtimeRTCSession",
    };

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClassNameW(nint hWnd, nint lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, nint lpString, int nMaxCount);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    private static List<TrayEntry> CollectSelfHostedOverflowIcons(uint explorerPid, List<TrayEntry> existing)
    {
        var result = new List<TrayEntry>();
        var existingKeys = new HashSet<string>(existing.Select(e => e.Key), StringComparer.Ordinal);
        var existingNamesNormalized = new HashSet<string>(
            existing.Where(e => e.Name is not null).Select(e => e.Name!.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var seenPids = new HashSet<uint>();

        EnumWindows((hWnd, _) =>
        {
            // 跳过已可见窗口（那是 taskbar 常显区的，已经被 MSAA 读过）
            if (IsWindowVisible(hWnd)) return true;

            // 读类名
            var className = new char[256];
            unsafe
            {
                fixed (char* p = className)
                {
                    if (!GetClassNameW(hWnd, (nint)p, 256)) return true;
                }
            }
            var cls = new string(className).TrimEnd('\0');
            if (cls.Length == 0) return true;

            // 跳过系统窗口
            if (OverflowSkipClasses.Contains(cls)) return true;

            // 跳过非自托管窗口
            if (!SelfHostedTrayWindowClasses.Contains(cls)) return true;

            // 拿 PID
            Native.GetWindowThreadProcessId(hWnd, out var procId);
            if (procId == 0 || procId == explorerPid) return true; // 跳过 Explorer 进程的

            // 同一进程只加一次（一个应用可能注册多个隐藏窗口，但图标只有一个）
            if (!seenPids.Add(procId)) return true;

            // 读窗口标题（有些应用把应用名放标题里，如 Qt51514QWindowIcon 的标题是 "微信"）
            var titleChars = new char[256];
            unsafe
            {
                fixed (char* pt = titleChars)
                {
                    GetWindowTextW(hWnd, (nint)pt, 256);
                }
            }
            var title = new string(titleChars).TrimEnd('\0').Trim();

            // 从进程名推断图标名称
            string? name = null;
            try
            {
                var proc = System.Diagnostics.Process.GetProcessById((int)procId);
                var procName = proc.ProcessName;

                // 先看窗口标题能不能用（有些 Qt 应用把中文应用名放标题）
                if (title.Length > 0 && title.Length < 64 && !title.Contains("QTray") && !title.Contains("MessageWindow"))
                {
                    name = title;
                }
                else
                {
                    name = procName switch
                    {
                        "Weixin" or "WeChatAppEx" => "微信",
                        "CloudVideo" => "腾讯会议",
                        "qianwen" => "千问",
                        "sesvc" => "360安全卫士",
                        "金山文档" => "金山文档",
                        "HwMdcCenter" or "HwMdcUI" => "华为控制中心",
                        "clash-verge" or "clash" => "Clash Verge",
                        "vmware-tray" => "VMware",
                        "MTXXServicePack" or "MTXXServicePkg" => "美图秀秀",
                        "Trae CN" => null, // BingLan 自己
                        _ => procName
                    };
                }

                if (name is null) return true; // 跳过 BingLan 自己或无法识别的

                // 跳过已经在 taskbar 常显区读出来的
                if (existingNamesNormalized.Contains(name)) return true;

                // 创建 entry（Source=selfhosted-overflow，让 TrayIconArtwork 能识别）
                var key = $"selfhosted.{procId}.{cls}";
                if (existingKeys.Contains(key)) return true;
                result.Add(new TrayEntry(key, name, "selfhosted-overflow", explorerPid, null, ProcessId: procId));
            }
            catch (ArgumentException) { /* 进程已退出 */ }
            catch (Exception) { /* 进程访问失败 */ }

            return true;
        }, 0);

        return result;
    }

    internal static uint ReadExplorerProcessId()
    {
        var tray = Native.FindWindowW("Shell_TrayWnd", null);
        return tray != 0 && Native.GetWindowThreadProcessId(tray, out var processId) != 0 ? processId : 0;
    }
}

[ComImport, Guid("618736E0-3C3D-11CF-810C-00AA00389B71"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
internal interface IAccessibleDispatch
{
    [DispId(-5001)] int ChildCount { get; }
}

internal static class Native
{
    [DllImport("BingLan.TrayContextNative.dll", ExactSpelling = true)]
    internal static extern int BingLanTrayShowContextMenu([In] int[] runtimeId, int runtimeIdLength,
        uint expectedExplorerPid, SafeWaitHandle cancellationHandle);
    internal delegate bool EnumProc(nint window, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern nint FindWindowW(string className, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern nint FindWindowExW(nint parent, nint childAfter, string? className, string? windowName);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool EnumWindows(EnumProc callback, nint parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool EnumChildWindows(nint parent, EnumProc callback, nint parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsWindowVisible(nint window);
    [DllImport("oleacc.dll")] internal static extern int AccessibleObjectFromWindow(nint window, uint objectId, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? accessible);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] internal static extern bool PostMessage(nint window, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] internal static extern bool IsWindow(nint window);
    internal const uint WM_CONTEXTMENU = 0x007B;
    internal const uint WM_LBUTTONDOWN = 0x00A1;
    internal const uint WM_LBUTTONUP = 0x00A2;
    internal const uint WM_RBUTTONDOWN = 0x00A5;
    internal const uint WM_RBUTTONUP = 0x00A6;
    internal const uint MK_RBUTTON = 0x0002;
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] internal static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, nint dwExtraInfo);
    internal const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    internal const uint MOUSEEVENTF_LEFTUP = 0x0004;
    internal const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    internal const uint MOUSEEVENTF_RIGHTUP = 0x0010;

    // ===== 找进程的自托管托盘消息窗口（隐藏的、不属于 Shell_TrayWnd）=====
    internal static nint FindSelfHostedTrayWindow(uint pid)
    {
        nint found = 0;
        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var windowPid);
            if (windowPid != pid) return true; // 继续
            var cls = ClassName(hWnd);
            // 跳过已知的非托盘消息窗口
            if (cls == "Shell_TrayWnd" || cls == "Progman" || cls == "WorkerW") return true;
            // 跳过 BingLan 自己的窗口
            if (cls.StartsWith("BingLan", StringComparison.OrdinalIgnoreCase)) return true;
            found = hWnd;
            return false; // 找到第一个就停
        }, 0);
        return found;
    }

    // ===== 检查进程是否有可见的顶层窗口（排除 DOCK 运行区的程序）=====
    internal static bool HasVisibleTopLevelWindow(uint pid)
    {
        var hasVisible = false;
        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var windowPid);
            if (windowPid != pid) return true;
            // 是这个进程的窗口
            if (IsWindowVisible(hWnd))
            {
                var cls = ClassName(hWnd);
                // 排除纯消息窗口（托盘自托管窗口通常不可见）
                // 只要找到一个可见的、不是自托管类的窗口就算在运行区
                if (cls == "Shell_TrayWnd" || cls == "Progman" || cls == "WorkerW") return true;
                // 托盘自托管窗口通常 IsWindowVisible=False，所以可见窗口基本都是主窗口
                hasVisible = true;
                return false; // 找到就停
            }
            return true;
        }, 0);
        return hasVisible;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, System.Text.StringBuilder text, int count);
    internal static string ClassName(nint window)
    {
        var text = new System.Text.StringBuilder(256);
        GetClassNameW(window, text, text.Capacity);
        return text.ToString();
    }
}

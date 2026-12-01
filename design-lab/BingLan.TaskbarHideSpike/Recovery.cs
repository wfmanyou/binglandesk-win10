using System.Diagnostics;
using System.Text.Json;

namespace BingLan.TaskbarHideSpike;

internal sealed record SavedBar(long Handle, string Class, bool Visible, bool Enabled);
internal sealed record SavedState(int SchemaVersion, Guid RunId, int OwnerPid, long OwnerStartedUtcTicks,
    long GuardDeadline, ExplorerIdentity Explorer, int AppBarState, SavedBar[] Bars)
{
    private static readonly JsonSerializerOptions ReadOptions = new() { RespectRequiredConstructorParameters = true };

    internal static SavedState Capture(Guid runId, int ownerPid, long ownerStarted, long guardDeadline,
        DesktopSnapshot desktop, int appBarState) =>
        new(1, runId, ownerPid, ownerStarted, guardDeadline, desktop.Explorer, appBarState,
            desktop.Bars.Select(bar => new SavedBar(bar.Handle, bar.Class, bar.Visible, bar.Enabled)).ToArray());

    internal (bool Visible, bool Enabled) Target(ExplorerIdentity explorer, Bar bar)
    {
        var saved = Explorer == explorer
            ? Bars.FirstOrDefault(item => item.Handle == bar.Handle && item.Class == bar.Class)
            : null;
        return (saved?.Visible ?? true, saved?.Enabled ?? true);
    }

    internal static SavedState Parse(string json)
    {
        var state = JsonSerializer.Deserialize<SavedState>(json, ReadOptions);
        if (state is null || state.SchemaVersion != 1 || state.RunId == Guid.Empty
            || state.OwnerPid <= 0 || state.OwnerStartedUtcTicks <= 0 || state.GuardDeadline <= 0
            || state.Explorer.Pid == 0 || state.Explorer.StartedUtcTicks <= 0
            || state.AppBarState is < 0 or > 3 || state.Bars is not { Length: > 0 }
            || state.Bars.Any(bar => bar is null || bar.Handle == 0 || !HideRules.IsTaskbar(bar.Class))
            || state.Bars.Select(bar => bar.Handle).Distinct().Count() != state.Bars.Length
            || state.Bars.Count(bar => bar.Class == "Shell_TrayWnd") != 1)
            throw new InvalidDataException("Invalid recovery state.");
        return state;
    }
}

internal static class Recovery
{
    private static readonly int SessionId = WindowsSessionId();
    internal static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BingLan.TaskbarHideSpike", $"session-{SessionId}");
    internal static readonly string StatePath = Path.Combine(DirectoryPath, "state.json");
    internal static readonly string GuardLogPath = Path.Combine(DirectoryPath, "guard.log");
    internal const string ManualHelp =
        "Run BingLan.TaskbarHideSpike.exe restore. If the taskbars are still unavailable, use Ctrl+Shift+Esc " +
        "to open Task Manager, restart Windows Explorer, then check Settings > Personalization > Taskbar > " +
        "Taskbar behaviors > Automatically hide the taskbar.";

    private static int WindowsSessionId()
    {
        using var process = Process.GetCurrentProcess();
        return process.SessionId;
    }

    internal static Mutex OpenMutex() => new(false, @"Local\BingLan.TaskbarHideSpike.Session");
    internal static string StopName(Guid id) => $@"Local\BingLan.TaskbarHideSpike.Stop.{id:N}";
    private static string ReadyName(Guid id) => $@"Local\BingLan.TaskbarHideSpike.Ready.{id:N}";

    internal static bool Acquire(Mutex mutex, int milliseconds)
    {
        try { return mutex.WaitOne(milliseconds); }
        catch (AbandonedMutexException) { return true; }
    }

    internal static void Save(SavedState state)
    {
        Directory.CreateDirectory(DirectoryPath);
        var temporary = Path.Combine(DirectoryPath, $"state-{state.RunId:N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, StatePath);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static SavedState? Load()
    {
        try
        {
            using var stream = new FileStream(StatePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return SavedState.Parse(reader.ReadToEnd());
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static bool StartGuard(Guid id)
    {
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(id));
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add("__guard");
        start.ArgumentList.Add(id.ToString("N"));

        using var child = Process.Start(start);
        return child is not null && ready.WaitOne(3000) && !child.HasExited;
    }

    internal static int Guard(Guid id, Action<string> log)
    {
        var state = Load();
        if (state?.RunId != id)
            return 0;
        var parentPid = state.OwnerPid;
        Process? parent = null;
        try
        {
            parent = Process.GetProcessById(parentPid);
            _ = parent.SafeHandle; // Keep the actual process object across PID reuse.
            if (parent.StartTime.ToUniversalTime().Ticks != state.OwnerStartedUtcTicks
                || !parent.ProcessName.Equals("BingLan.TaskbarHideSpike", StringComparison.OrdinalIgnoreCase))
            {
                parent.Dispose();
                parent = null;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            parent?.Dispose();
            parent = null;
        }

        using (parent)
        {
            if (parent is not null && EventWaitHandle.TryOpenExisting(ReadyName(id), out var ready))
            {
                using (ready)
                    ready.Set();
                log($"guard-ready parent={parentPid} run={id:N}");
            }

            var remaining = (int)Math.Clamp(state.GuardDeadline - Environment.TickCount64, 0, 910_000);
            if (parent is null || parent.WaitForExit(remaining))
            {
                log($"guard parent-exited run={id:N}");
                return Restore(id, log);
            }

            // The deadline has passed. Let the stopped run release the mutex and finish
            // cleanup. If it is blocked in Win32, end only the verified experiment process
            // before replaying the journal, so it cannot resume and hide a restored bar.
            SignalStop(id);
            log($"guard deadline run={id:N}");
            if (!parent.WaitForExit(1500))
            {
                using var mutex = OpenMutex();
                if (Acquire(mutex, 0))
                {
                    try { return RestoreLocked(id, false, log); }
                    finally { mutex.ReleaseMutex(); }
                }

                if (Load()?.RunId != id)
                    return 0;
                if (!parent.HasExited)
                {
                    log($"guard terminating stalled experiment parent={parentPid}");
                    try { parent.Kill(); }
                    catch (InvalidOperationException) when (parent.HasExited) { }
                    if (!parent.WaitForExit(2000))
                        return Failed(log, "Experiment did not stop at the recovery deadline.");
                }
            }
            return Restore(id, log);
        }
    }

    private static void SignalStop(Guid id)
    {
        if (EventWaitHandle.TryOpenExisting(StopName(id), out var signal))
        {
            using (signal)
                signal.Set();
        }
    }

    internal static int Restore(Guid? id, Action<string> log)
    {
        // Inspect the atomically published journal before waiting for the active run's mutex.
        // The matching run can then stop and restore through the same entry point.
        SavedState? observed = null;
        try { observed = Load(); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            log($"state read failed: {ex.Message}");
        }

        if (id is null && observed is not null)
            SignalStop(observed.RunId);

        using var mutex = OpenMutex();
        if (!Acquire(mutex, 6000))
            return Failed(log, "Experiment or recovery is still active.");
        try
        {
            return RestoreLocked(id ?? observed?.RunId, id is null && observed is null, log);
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static int RestoreLocked(Guid? expected, bool allowMissing, Action<string> log)
    {
        SavedState? state = null;
        var invalid = false;
        try { state = Load(); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            invalid = true;
            log($"state read failed: {ex.Message}");
        }

        if (!invalid && (state is null ? !allowMissing : expected is { } id && state.RunId != id))
            return 0;

        var ops = new TaskbarOps(log);
        var deadline = Environment.TickCount64 + 2500;
        var appBarSent = new HashSet<ExplorerIdentity>();
        long stableSince = 0;
        ExplorerIdentity stableExplorer = default;
        HashSet<long> stableBars = [];
        while (Environment.TickCount64 < deadline)
        {
            var desktop = ops.ReadDesktop();
            var primary = desktop.Primary;
            if (desktop.Bars.Length != 0)
            {
                var appBarMatches = state is null || (primary is not null && TaskbarOps.ReadAppBar(primary) == state.AppBarState);
                if (!appBarMatches && primary is not null && state is not null && !appBarSent.Contains(desktop.Explorer)
                    && ops.SetAppBar(primary, state.AppBarState, () => true))
                    appBarSent.Add(desktop.Explorer);

                var matches = appBarMatches;
                foreach (var bar in desktop.Bars)
                {
                    var target = state?.Target(desktop.Explorer, bar) ?? (Visible: true, Enabled: true);
                    if (bar.Visible == target.Visible && bar.Enabled == target.Enabled)
                        continue;
                    matches = false;
                    ops.Apply(bar, target.Visible, target.Enabled, "restore", () => true);
                }

                var handles = desktop.Bars.Select(bar => bar.Handle).ToHashSet();
                var now = Environment.TickCount64;
                if (!matches || stableExplorer != desktop.Explorer || !stableBars.SetEquals(handles))
                {
                    stableSince = now;
                    stableExplorer = desktop.Explorer;
                    stableBars = handles;
                }
                else if (now - stableSince >= 200)
                {
                    if (invalid)
                        return Failed(log, "Taskbar windows recovered, but the original auto-hide state could not be read.");
                    if (state is not null)
                    {
                        try { File.Delete(StatePath); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            return Failed(log, $"Could not remove the recovery journal: {ex.Message}");
                        }
                    }
                    log($"restore verified pid={desktop.Explorer.Pid} taskbars={handles.Count}");
                    return 0;
                }
            }
            else
            {
                stableExplorer = default;
            }
            Thread.Sleep(75);
        }

        return Failed(log, $"Could not verify all taskbar states. Recovery file: {StatePath}");
    }

    internal static int Failed(Action<string> log, string message)
    {
        log($"restore failed: {message}");
        log(ManualHelp);
        return 4;
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using BingLan.Core.Dock;

namespace BingLan.Core.Taskbar;

public enum TaskbarFullHideForeground { Unknown, Ordinary, Panel, Taskbar, Popup }

public readonly record struct TaskbarFullHideDecision(bool Show, bool PanelSession, bool SessionEnded);

public static class TaskbarFullHideRules
{
    public static string? UnavailableReason(bool supported, bool remoteSession) =>
        !supported ? "此系统不支持冰蓝任务栏完全隐藏。"
        : remoteSession ? "远程桌面会话期间暂停完全隐藏。"
        : null;

    public static TaskbarFullHideForeground Classify(string name, string? process)
    {
        if (name.Length == 0 || process is null) return TaskbarFullHideForeground.Unknown;
        return ShellSurfaceWindows.ClassifySystemMenu(name, process) switch
        {
            SystemSurfaceKind.Taskbar => TaskbarFullHideForeground.Taskbar,
            SystemSurfaceKind.TaskbarPopup => name is "TopLevelWindowForOverflowXamlIsland"
                or "NotifyIconOverflowWindow" or "LauncherTipContextMenu"
                ? TaskbarFullHideForeground.Panel : TaskbarFullHideForeground.Popup,
            SystemSurfaceKind.GlobalSystemMenu => TaskbarFullHideForeground.Panel,
            _ => TaskbarFullHideForeground.Ordinary
        };
    }

    // Strict full-hide never lends the taskbar to Start, Win+X, tray or foreground transitions.
    public static TaskbarFullHideDecision Decide(TaskbarFullHideForeground foreground, bool panelSession,
        bool revealing, long foregroundMs, bool pointerOverBar, bool taskbarMenuOpen = false) =>
        new(Show: false, PanelSession: false, SessionEnded: false);

    public static bool ShouldReleaseFocus(bool initial, bool sessionEnded, long? sinceMinimizeMs, bool modifierHeld) => false;

    public static bool CanChangeVisibility(bool show, bool inputEnabled) => show == inputEnabled;
}

// The recovery state describes the user's original setting across Explorer restarts.
public sealed record TaskbarFullHideShell(uint ExplorerPid, long ExplorerStartedUtcTicks, long[] TaskbarHandles);

public sealed record TaskbarFullHideJournal(int SchemaVersion, Guid RunId, int HostPid,
    long HostStartedUtcTicks, [property: JsonRequired] int OriginalAppBarFlags,
    TaskbarFullHideShell? Shell = null)
{
    public const int CurrentSchemaVersion = 1;

    public static TaskbarFullHideJournal? Parse(string json)
    {
        try
        {
            var record = JsonSerializer.Deserialize<TaskbarFullHideJournal>(json);
            return record is { SchemaVersion: CurrentSchemaVersion, HostPid: > 0,
                HostStartedUtcTicks: > 0 and <= 3155378975999999999L, OriginalAppBarFlags: >= 0 and <= 3 }
                && record.RunId != Guid.Empty
                && (record.Shell is null || record.Shell is { ExplorerPid: > 0,
                    ExplorerStartedUtcTicks: > 0 and <= 3155378975999999999L, TaskbarHandles.Length: > 0 }
                    && record.Shell.TaskbarHandles.All(handle => handle != 0)) ? record : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

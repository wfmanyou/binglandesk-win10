using System.Diagnostics;
using Microsoft.Win32;

namespace BingLan.App.Services;

/// <summary>
/// 开机启动注册：应用以管理员身份运行（manifest requireAdministrator），
/// 注册表 Run 键无法提权，改用计划任务（登录触发 + 最高权限，UAC 不弹窗）。
/// 兼容旧版 Run 键注册：检测到时视为已启用，切换开关时顺带清理。
/// </summary>
internal sealed class StartupRegistration(string executablePath, bool canModify)
{
    internal const string ValueName = "BingLan";
    private const string TaskName = "BingLanDesktop";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string _command = $"\"{executablePath}\"";

    internal bool CanModify { get; } = canModify;

    internal bool IsEnabled()
    {
        // 计划任务存在即视为已启用
        if (RunSchtasks("/Query", "/TN", TaskName) == 0)
        {
            return true;
        }

        // 兼容旧版 Run 键方式
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(ValueName) is string value
            && string.Equals(value, _command, StringComparison.OrdinalIgnoreCase);
    }

    internal void SetEnabled(bool enabled)
    {
        if (!CanModify)
        {
            return;
        }

        if (enabled)
        {
            // 迁移：清掉旧 Run 键，避免双重启动
            RemoveLegacyRunKey();
            RunSchtasks("/Create", "/TN", TaskName, "/TR", _command,
                "/SC", "ONLOGON", "/RL", "HIGHEST", "/F");
        }
        else
        {
            RunSchtasks("/Delete", "/TN", TaskName, "/F");
            RemoveLegacyRunKey();
        }
    }

    private static int RunSchtasks(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return -1;
            }

            process.WaitForExit(15000);
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static void RemoveLegacyRunKey()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch
        {
        }
    }
}

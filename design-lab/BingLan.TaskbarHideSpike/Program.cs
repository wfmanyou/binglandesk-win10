using System.Globalization;

namespace BingLan.TaskbarHideSpike;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["selftest"]:
                    return SelfTest.Run();
                case ["probe"]:
                    return Probe();
                case ["restore"]:
                    return Recovery.Restore(null, Print);
                case ["run", ..] when TryRunOptions(args.AsSpan(1), out var seconds, out var path, out var noGuard):
                    if (!string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath),
                        "BingLan.TaskbarHideSpike", StringComparison.OrdinalIgnoreCase))
                    {
                        Print("run requires the BingLan.TaskbarHideSpike.exe apphost");
                        return 3;
                    }
                    using (var writer = OpenLog(path))
                        return new RunSession(seconds, noGuard, message => WriteWithFile(message, writer, true)).Execute();
                case ["__guard", var token] when Guid.TryParseExact(token, "N", out var id):
                    TextWriter? guardLog = null;
                    try { guardLog = OpenLog(Recovery.GuardLogPath, allowGuardLog: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Print($"guard log unavailable: {ex.Message}");
                    }
                    using (guardLog)
                    {
                        Action<string> log = message => WriteWithFile(message, guardLog, false);
                        try { return Recovery.Guard(id, log); }
                        catch (Exception ex) { return Recovery.Failed(log, ex.Message); }
                    }
                default:
                    Console.Error.WriteLine("Usage: BingLan.TaskbarHideSpike.exe probe | selftest | restore | run --seconds N [--log PATH] [--no-guard]");
                    return 2;
            }
        }
        catch (Exception ex)
        {
            return args is ["restore"] or ["__guard", ..] ? Recovery.Failed(Print, ex.Message) : Error(ex.Message);
        }
    }

    private static int Error(string message)
    {
        Print(message);
        return 1;
    }

    private static int Probe()
    {
        var desktop = new TaskbarOps(Print).ReadDesktop();
        if (desktop.Primary is not { } primary)
        {
            foreach (var bar in desktop.Bars)
                Print(bar.Description);
            return Error($"No primary Explorer taskbar was found. Desktop={TaskbarOps.DesktopName()} auto-hide=unknown.");
        }

        var flags = TaskbarOps.ReadAppBar(primary);
        Print($"Windows={Environment.OSVersion.Version} auto-hide={((flags & Native.AutoHide) != 0)} appbar=0x{flags:X}");
        foreach (var bar in desktop.Bars)
            Print(bar.Description);
        return 0;
    }

    internal static bool TryRunOptions(ReadOnlySpan<string> args, out int seconds, out string? path, out bool noGuard)
    {
        seconds = 0;
        path = null;
        noGuard = false;

        while (!args.IsEmpty)
        {
            switch (args)
            {
                case ["--seconds", var value, ..] when seconds == 0
                    && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds)
                    && seconds is >= 10 and <= 900:
                    args = args[2..];
                    break;
                case ["--log", var log, ..] when path is null && !string.IsNullOrWhiteSpace(log)
                    && !log.StartsWith("--", StringComparison.Ordinal):
                    path = log;
                    args = args[2..];
                    break;
                case ["--no-guard", ..] when !noGuard:
                    noGuard = true;
                    args = args[1..];
                    break;
                default:
                    return false;
            }
        }
        return seconds != 0;
    }

    private static StreamWriter? OpenLog(string? path, bool allowGuardLog = false)
    {
        if (path is null)
            return null;
        path = Path.GetFullPath(path);
        if (!allowGuardLog && path.StartsWith(Path.GetFullPath(Recovery.DirectoryPath) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a log outside the recovery directory.");

        if (allowGuardLog)
            Directory.CreateDirectory(Recovery.DirectoryPath);
        return new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true,
        };
    }

    private static string Line(string message)
    {
        var clean = message.Replace('\r', ' ').Replace('\n', ' ');
        return $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {clean}";
    }

    private static void Print(string message) => SafeWrite(Console.Out, Line(message));

    private static void WriteWithFile(string message, TextWriter? file, bool console)
    {
        var line = Line(message);
        // A console or redirected log can disappear while the window is being closed.
        if (file is not null)
            SafeWrite(file, line);
        if (console)
            SafeWrite(Console.Out, line);
    }

    private static void SafeWrite(TextWriter writer, string line)
    {
        try { writer.WriteLine(line); }
        catch (IOException) { }
    }
}

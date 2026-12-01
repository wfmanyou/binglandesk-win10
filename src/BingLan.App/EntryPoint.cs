using BingLan.App.Taskbar;

namespace BingLan.App;

internal static class EntryPoint
{
    [STAThread]
    internal static int Main(string[] args)
    {
        // The host re-runs this executable with the guard switch so the guard exists
        // wherever the app runs from, even in output folders that never receive the
        // renamed copy.
        if (args is [TaskbarFullHideRecovery.GuardSwitch, var runId]
            && Guid.TryParseExact(runId, "N", out var run))
        {
            return TaskbarFullHideRecovery.Watch(run);
        }
        if (string.Equals(System.IO.Path.GetFileName(Environment.ProcessPath), TaskbarFullHideRecovery.GuardImageName,
                StringComparison.OrdinalIgnoreCase))
        {
            return args switch
            {
                ["--restore-taskbar"] => TaskbarFullHideRecovery.Restore(attempts: 30) ? 0 : 1,
                _ => 2
            };
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}

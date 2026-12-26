using System.Windows.Forms;

namespace EnergyStarNext;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--selftest")) return Tests.Run();

        bool dryRun = args.Contains("--dry-run");
        bool once = args.Contains("--once");
        Log.Echo = dryRun;

        ApplicationConfiguration.Initialize();
        var settings = Settings.Load();
        if (dryRun) settings.DryRun = true;

        // --once：只跑一轮决策然后退出，用于观察/排障（配合 --dry-run 不会真的改任何进程；--battery 强制按离电跑）
        if (once)
        {
            using var engine = new Engine(settings, useHook: false, startTimer: false);
            engine.Init(args.Contains("--battery") || SysPower.IsOnBattery());
            if (!dryRun) Console.WriteLine($"throttled={engine.ThrottledCount}");
            return 0;
        }

        using var ctx = new TrayContext(settings);
        if (args.Contains("--open")) ctx.ShowMain();
        Application.Run(ctx);
        return 0;
    }
}

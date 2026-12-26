using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace EnergyStarNext;

public partial class App : Application
{
    private const string MutexName = "Local\\EnergyStarNext.SingleInstance";
    private const string ExitRequestMessage = "EnergyStarNext.ExitRequest";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string? cls, string title);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private Window? _window;
    private Mutex? _mutex;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => Log.Info("unhandled: " + e.Message + " | " + e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmd = Environment.GetCommandLineArgs();

        if (cmd.Contains("--selftest"))
        {
            Environment.ExitCode = Tests.Run();
            Exit();
            return;
        }

        // --check-update：命令行检查一次更新并打印结果（不启动界面；exit code 0=检查成功，1=检查失败）
        if (cmd.Contains("--check-update"))
        {
            var ver = typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);
            var cur = new Version(ver.Major, ver.Minor, Math.Max(ver.Build, 0));
            var r = Task.Run(() => Updater.CheckAsync(cur)).GetAwaiter().GetResult();
            if (!r.Ok)
            {
                Console.WriteLine("update check failed: " + r.Error);
                Environment.ExitCode = 1;
            }
            else
            {
                Console.WriteLine($"current=v{r.Current} latest=v{r.Latest} hasUpdate={r.HasUpdate} asset={r.AssetName} size={r.AssetSize} release={r.ReleaseUrl}");
                Environment.ExitCode = 0;
            }
            Exit();
            return;
        }

        // --exit：请正在运行的实例优雅退出（还原节流与刷新率），供安装器 / 升级脚本在覆盖前调用
        if (cmd.Contains("--exit"))
        {
            Environment.ExitCode = RequestRunningInstanceExit();
            Exit();
            return;
        }

        bool dryRun = cmd.Contains("--dry-run");
        bool once = cmd.Contains("--once");
        Log.Echo = dryRun;

        var settings = Settings.Load();
        if (dryRun) settings.DryRun = true;

        if (once)
        {
            using (var engine = new Engine(settings, useHook: false, startTimer: false))
            {
                engine.Init(cmd.Contains("--battery") || SysPower.IsOnBattery());
                if (!dryRun) Console.WriteLine($"throttled={engine.ThrottledCount}");
            }
            Exit();
            return;
        }

        // 单实例：已有实例就把它的窗口拉到前台，自己退出，避免两个实例互相还原对方的节流/刷新率
        if (!dryRun)
        {
            _mutex = new Mutex(true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                var hwnd = FindWindowW(null, "EnergyStar Next");
                if (hwnd != IntPtr.Zero)
                {
                    ShowWindow(hwnd, 5);
                    SetForegroundWindow(hwnd);
                }
                Log.Info("second instance: activated existing window and exited");
                Exit();
                return;
            }
        }

        _window = new MainWindow(settings);
        _window.Activate();
    }

    private static bool RunningInstanceAlive()
    {
        try
        {
            if (!Mutex.TryOpenExisting(MutexName, out var m)) return false;
            m.Dispose();
            return true;
        }
        catch
        {
            return true; // 判断不了就当作还在跑，交给超时分支处理
        }
    }

    private static int RequestRunningInstanceExit()
    {
        if (!RunningInstanceAlive()) return 0;
        uint msg = RegisterWindowMessageW(ExitRequestMessage);
        if (msg != 0) PostMessageW((IntPtr)0xFFFF, msg, IntPtr.Zero, IntPtr.Zero);
        for (int i = 0; i < 100; i++)
        {
            Thread.Sleep(100);
            if (!RunningInstanceAlive()) return 0;
        }
        return 1;
    }
}

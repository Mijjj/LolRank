using System.Windows;
using LolRank.Core;

namespace LolRank;

public partial class App : Application
{
    private static Mutex? _single;

    /// <summary>重启自己之前先释放单实例锁，否则新进程会以为已经在运行。</summary>
    public static void ReleaseSingleInstance()
    {
        try { _single?.ReleaseMutex(); } catch { }
        _single?.Dispose();
        _single = null;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Contains("--probe-cmdline"))
        {
            SelfTest.ProbeCommandLine();
            Shutdown();
            return;
        }
        if (e.Args.Contains("--bounds-test"))
        {
            await UI.UiPreview.BoundsTestAsync();
            Shutdown();
            return;
        }
        if (e.Args.Contains("--render-ui"))
        {
            await UI.UiPreview.RenderAsync();
            Shutdown();
            return;
        }
        if (e.Args.Contains("--selftest") || e.Args.Contains("--ocrfile"))
        {
            await SelfTest.RunAsync(e.Args);
            Shutdown();
            return;
        }
        _single = new Mutex(true, "LolRank.SingleInstance", out var created);
        if (!created)
        {
            MessageBox.Show("LolRank 已经在运行（看看系统托盘）。", "LolRank");
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Warn("未处理异常: " + args.Exception);
            args.Handled = true;
        };
        base.OnStartup(e);
        new UI.MainWindow().Show();
    }
}

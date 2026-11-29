using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LolRank.Core;

namespace LolRank.UI;

/// <summary>LolRank.exe --render-ui：用真实历史数据把主窗口各页和结算卡渲染成 PNG（检查界面用）。</summary>
public static class UiPreview
{
    public static async Task RenderAsync()
    {
        try
        {
            var svc = new GameService();
            var main = new MainWindow(svc, live: false) { Left = -20000, Top = -20000, ShowActivated = false };
            main.Show();
            foreach (var (tab, name) in new[] { (0, "main"), (1, "cumulative"), (2, "history"), (3, "settings") })
            {
                main.Tabs.SelectedIndex = tab;
                await Settle();
                Save((FrameworkElement)main.Content, $"ui-{name}.png", main.Background);
            }
            // 不同窗口尺寸（对应常见分辨率/缩放下的可用空间）
            main.Tabs.SelectedIndex = 0;
            foreach (var (w, h) in new[] { (820, 640), (820, 547), (640, 420) })
            {
                main.Width = w;
                main.Height = h;
                await Settle();
                Save((FrameworkElement)main.Content, $"ui-main-{w}x{h}.png", main.Background);
            }
            main.Close();

            // 累计页的几种时间范围（只改内存里的设置，不保存）
            var savedRange = svc.Settings.CumulativeRange;
            foreach (var range in new[] { "Today", "Last7", "Custom" })
            {
                svc.Settings.CumulativeRange = range;
                if (range == "Custom") (svc.Settings.CumulativeFrom, svc.Settings.CumulativeTo) = (new DateTime(2026, 11, 1), new DateTime(2026, 11, 30));
                var w = new MainWindow(svc, live: false) { Left = -20000, Top = -20000, ShowActivated = false };
                w.Show();
                w.Tabs.SelectedIndex = 1;
                await Settle();
                Save((FrameworkElement)w.Content, $"ui-cumulative-{range}.png", w.Background);
                w.Close();
            }
            svc.Settings.CumulativeRange = savedRange;

            GameResult? last;
            lock (svc.History) last = svc.History.Games.OrderByDescending(g => g.Time).FirstOrDefault();
            if (last != null)
            {
                var card = new ResultCard(svc.Settings, () => { });
                card.ShowGame(last);
                card.Left = -20000;
                await Settle();
                Save((FrameworkElement)card.Content, "ui-card.png", new SolidColorBrush(Color.FromRgb(0x3B, 0x4A, 0x63)));
                card.Close();
            }
            Log.Info("界面预览已输出到数据目录 ui-*.png");
        }
        catch (Exception ex)
        {
            Log.Warn("界面预览失败: " + ex);
        }
    }

    /// <summary>LolRank.exe --bounds-test：验证主窗口位置/大小的恢复与自动保存，结果写入 bounds-test.txt。</summary>
    public static async Task BoundsTestAsync()
    {
        var lines = new List<string>();
        try
        {
            var svc = new GameService();
            (svc.Settings.MainLeft, svc.Settings.MainTop, svc.Settings.MainWidth, svc.Settings.MainHeight, svc.Settings.MainMaximized)
                = (100, 80, 900, 700, false);
            svc.SaveSettings();

            var main = new MainWindow(svc);
            main.Show();
            await Settle();
            lines.Add($"恢复：Left={main.Left} Top={main.Top} W={main.ActualWidth} H={main.ActualHeight}（期望 100/80/900/700）");

            (main.Left, main.Top, main.Width, main.Height) = (300, 200, 1000, 720);
            await Task.Delay(1800);
            var s = Store.Load<Settings>("settings.json");
            lines.Add($"移动后自动保存：Left={s.MainLeft} Top={s.MainTop} W={s.MainWidth} H={s.MainHeight}（期望 300/200/1000/720）");

            (main.Left, main.Top) = (-30000, -30000);
            await Task.Delay(1800);
            var svc2 = new GameService();
            var main2 = new MainWindow(svc2);
            lines.Add($"保存的位置在屏幕外时：WindowStartupLocation={main2.WindowStartupLocation}（期望 CenterScreen）");
            main2.Close();
            main.ExitForTest();
        }
        catch (Exception ex)
        {
            lines.Add("异常: " + ex);
        }
        File.WriteAllLines(Store.PathOf("bounds-test.txt"), lines);
    }

    private static async Task Settle()
    {
        for (var i = 0; i < 3; i++)
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(200);
    }

    private static void Save(FrameworkElement el, string file, Brush? backdrop = null)
    {
        el.UpdateLayout();
        int w = (int)Math.Ceiling(el.ActualWidth), h = (int)Math.Ceiling(el.ActualHeight);
        var rtb = new RenderTargetBitmap(w * 2, h * 2, 192, 192, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            if (backdrop != null) dc.DrawRectangle(backdrop, null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(el), null, new Rect(0, 0, w, h));
        }
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Store.PathOf(file));
        enc.Save(fs);
    }
}

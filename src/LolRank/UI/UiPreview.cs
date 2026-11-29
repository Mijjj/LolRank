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
            main.Close();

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

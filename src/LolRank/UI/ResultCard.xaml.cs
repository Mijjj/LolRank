using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LolRank.Core;
using LolRank.Ocr;

namespace LolRank.UI;

/// <summary>
/// 对局结束后的结算悬浮卡：置顶、不抢焦点，WeGame 评分识别出来后通过 ShowGame 刷新。
/// 位置由设置决定：WeGame 评分弹窗上方 / 桌面右上角 / 记住拖动后的位置；
/// 跑到屏幕外时自动拉回来（参考 LeagueAkari 的 repositionWindowIfInvisible）。
/// </summary>
public partial class ResultCard : Window
{
    /// <summary>卡片四周给阴影留的透明边距（与 XAML 里 Border 的 Margin 一致）。</summary>
    private const double ShadowMargin = 10;

    public event Action? DetailsRequested;

    private readonly Settings _settings;
    private readonly Action _saveSettings;
    private readonly DispatcherTimer _follow;
    private bool _userMoved;

    public ResultCard(Settings settings, Action saveSettings)
    {
        _settings = settings;
        _saveSettings = saveSettings;
        InitializeComponent();

        // WeGame 的评分弹窗可能比我们晚出现、也可能被挪动：跟着它走，直到用户自己拖动卡片
        _follow = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Place(), Dispatcher);
        Closed += (_, _) => _follow.Stop();
    }

    public void ShowGame(GameResult g)
    {
        List.ItemsSource = null;
        List.ItemsSource = g.Players.OrderBy(p => p.Rank).ToList();
        ResultText.Text = g.ResultText;
        var color = g.Win ? Color.FromRgb(0x4A, 0xDE, 0x80) : Color.FromRgb(0xE0, 0x60, 0x5A);
        ResultText.Foreground = new SolidColorBrush(color);
        ResultPill.Background = new SolidColorBrush(Color.FromArgb(0x26, color.R, color.G, color.B));
        Meta.Text = string.Join(" · ", new[] { g.ModeName, g.DurationText, g.PartyText }.Where(s => s.Length > 0));
        Footer.Text = g.ScoresComplete
            ? "伤害 / 评价 → 总分"
            : $"正在识别 WeGame 评价… {g.ScoredCount}/{g.Players.Count}";

        if (!IsVisible)
        {
            Show();
            UpdateLayout();
            Place();
            if (_settings.CardPosition == "AboveWeGame") _follow.Start();
        }
    }

    private void Place()
    {
        if (_userMoved) return;
        var work = SystemParameters.WorkArea;
        var w = ActualWidth > 0 ? ActualWidth : Width;
        var h = ActualHeight > 0 ? ActualHeight : 440;

        double left, top;
        switch (_settings.CardPosition)
        {
            case "TopRight":
                left = work.Right - w + ShadowMargin - 8;
                top = work.Top - ShadowMargin + 8;
                break;
            case "Remember" when _settings.CardLeft is { } l && _settings.CardTop is { } t:
                left = l;
                top = t;
                break;
            default:
                // WeGame 评分弹窗上方，右边对齐；弹窗还没出现时先放在屏幕右下角
                var dpi = VisualTreeHelper.GetDpi(this);
                if (ScreenCapture.FindWeGamePopup() is { } r)
                {
                    left = r.Right / dpi.DpiScaleX - w + ShadowMargin;
                    top = r.Top / dpi.DpiScaleY - h + ShadowMargin - 6;
                }
                else
                {
                    left = work.Right - w + ShadowMargin - 8;
                    top = work.Bottom - h + ShadowMargin - 8;
                }
                break;
        }

        (Left, Top) = KeepOnScreen(left, top, w, h);
    }

    /// <summary>保证卡片整个落在虚拟屏幕内（多显示器、拔掉副屏后记住的位置等情况）。</summary>
    private static (double left, double top) KeepOnScreen(double left, double top, double w, double h)
    {
        var minX = SystemParameters.VirtualScreenLeft - ShadowMargin;
        var minY = SystemParameters.VirtualScreenTop - ShadowMargin;
        var maxX = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - w + ShadowMargin;
        var maxY = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - h + ShadowMargin;
        return (Math.Clamp(left, minX, Math.Max(minX, maxX)), Math.Clamp(top, minY, Math.Max(minY, maxY)));
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        var (x, y) = (Left, Top);
        DragMove();
        if (Math.Abs(Left - x) < 1 && Math.Abs(Top - y) < 1) return;

        _userMoved = true;
        _follow.Stop();
        (Left, Top) = KeepOnScreen(Left, Top, ActualWidth, ActualHeight);
        if (_settings.CardPosition == "Remember")
        {
            _settings.CardLeft = Left;
            _settings.CardTop = Top;
            _saveSettings();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>打开主窗口查看这局；悬浮卡保留（用户自己点 × 或下一局开始时才关）。</summary>
    private void Details_Click(object sender, RoutedEventArgs e) => DetailsRequested?.Invoke();
}

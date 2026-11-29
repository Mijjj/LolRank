using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LolRank.Core;
using LolRank.Ocr;

namespace LolRank.UI;

/// <summary>
/// 对局结束后右下角的结算悬浮卡：置顶、不抢焦点；WeGame 的评分弹窗在时贴在它左边。
/// WeGame 评分识别出来后通过 ShowGame 刷新。
/// </summary>
public partial class ResultCard : Window
{
    public event Action? DetailsRequested;
    private bool _positioned;

    public ResultCard()
    {
        InitializeComponent();
    }

    public void ShowGame(GameResult g)
    {
        List.ItemsSource = null;
        List.ItemsSource = g.Players.OrderBy(p => p.Rank).ToList();
        ResultText.Text = g.ResultText;
        var color = g.Win ? Color.FromRgb(0x4A, 0xDE, 0x80) : Color.FromRgb(0xE0, 0x60, 0x5A);
        ResultText.Foreground = new SolidColorBrush(color);
        ResultPill.Background = new SolidColorBrush(Color.FromArgb(0x26, color.R, color.G, color.B));
        Meta.Text = string.Join(" · ", new[] { g.ModeName, g.DurationText }.Where(s => s.Length > 0));
        Footer.Text = g.ScoresComplete
            ? "伤害 / 评价 → 总分"
            : $"正在识别 WeGame 评价… {g.ScoredCount}/{g.Players.Count}";

        if (!IsVisible) Show();
        if (!_positioned)
        {
            UpdateLayout();
            PlaceNearWeGame();
            _positioned = true;
        }
    }

    /// <summary>放在 WeGame 评分弹窗左边，底边对齐；没有弹窗就放屏幕右下角。</summary>
    private void PlaceNearWeGame()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var work = SystemParameters.WorkArea;
        var h = ActualHeight > 0 ? ActualHeight : 420;
        var popup = ScreenCapture.FindWeGamePopup();
        if (popup is { } r)
        {
            var left = r.Left / dpi.DpiScaleX - Width + 4;
            var bottom = r.Bottom / dpi.DpiScaleY;
            Left = Math.Max(work.Left, left);
            Top = Math.Max(work.Top, Math.Min(bottom, work.Bottom) - h);
        }
        else
        {
            Left = work.Right - Width - 8;
            Top = work.Bottom - h - 8;
        }
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Details_Click(object sender, MouseButtonEventArgs e)
    {
        DetailsRequested?.Invoke();
        Close();
    }
}

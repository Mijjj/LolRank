using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using LolRank.Core;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace LolRank.UI;

public partial class MainWindow : Window
{
    private readonly GameService _svc = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Forms.NotifyIcon _tray;
    private bool _exiting;

    public MainWindow()
    {
        InitializeComponent();

        _tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "LolRank",
            Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip(),
        };
        _tray.ContextMenuStrip.Items.Add("显示", null, (_, _) => ShowFront());
        _tray.ContextMenuStrip.Items.Add("退出", null, (_, _) => ExitApp());
        _tray.DoubleClick += (_, _) => ShowFront();

        Log.Line += line => Dispatcher.BeginInvoke(() => AppendLog(line));
        _svc.ResultUpdated += g => Dispatcher.BeginInvoke(() => OnResult(g));
        _svc.ConnectionChanged += _ => Dispatcher.BeginInvoke(UpdateStatus);
        // 连接问题（例如找不到客户端的原因）也会变化，定时刷新一下状态栏
        new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) => UpdateStatus(), Dispatcher).Start();

        LoadSettingsToUi();
        RefreshGameList(null);
        RefreshCumulative();
        UpdateStatus();
        _ = _svc.RunAsync(_cts.Token);
        Log.Info($"LolRank 启动，数据目录 {Store.DataDir}");
    }

    private void UpdateStatus()
    {
        var lcu = _svc.LcuStatus;
        StatusBar.Text = lcu;
        LcuState.Text = "LoL 客户端：" + lcu;
    }

    private void AppendLog(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        if (LogBox.LineCount > 2000) LogBox.Text = LogBox.Text[(LogBox.Text.Length / 2)..];
        LogBox.ScrollToEnd();
    }

    // ---------- 对局展示 ----------

    private void OnResult(GameResult g)
    {
        RefreshGameList(g.GameId);
        RefreshCumulative();
        Tabs.SelectedIndex = 0;
        ShowFront();
    }

    private void RefreshGameList(long? selectId)
    {
        List<GameResult> games;
        lock (_svc.History) games = _svc.History.Games.OrderByDescending(x => x.Time).ToList();
        var keep = selectId ?? (GameCombo.SelectedItem as GameResult)?.GameId;
        GameCombo.ItemsSource = games;
        GameCombo.SelectedItem = games.FirstOrDefault(x => x.GameId == keep) ?? games.FirstOrDefault();
        ShowGame(GameCombo.SelectedItem as GameResult);
    }

    private void ShowGame(GameResult? g)
    {
        GameGrid.ItemsSource = null;
        if (g == null)
        {
            GameInfo.Text = "还没有对局。打完一局海克斯大乱斗会自动出现，也可以点「读取最近一局」。";
            return;
        }
        GameGrid.ItemsSource = g.Players;
        GameInfo.Text = $"{g.Time:yyyy-MM-dd HH:mm}  {(g.Win ? "胜利" : "失败")}  队列 {g.QueueId}  大区 {g.PlatformId}    {g.WegameStatus}";
    }

    private void RefreshCumulative()
    {
        var games = _svc.CumulativeGames().ToList();
        CumGrid.ItemsSource = Scoring.Cumulative(games);
        var since = _svc.Settings.CumulativeSince == DateTime.MinValue
            ? "全部历史"
            : $"{_svc.Settings.CumulativeSince:MM-dd HH:mm} 之后";
        CumInfo.Text = $"统计范围：{since}，共 {games.Count} 局";
    }

    private void GameCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ShowGame(GameCombo.SelectedItem as GameResult);

    private async void LoadLatest_Click(object sender, RoutedEventArgs e)
    {
        ((Button)sender).IsEnabled = false;
        try { await _svc.LoadLatestAsync(force: true); }
        finally { ((Button)sender).IsEnabled = true; }
    }

    private async void Ocr_Click(object sender, RoutedEventArgs e)
    {
        if (GameCombo.SelectedItem is not GameResult g) return;
        OcrButton.IsEnabled = false;
        OcrButton.Content = "识别中…";
        try
        {
            await Task.Run(() => _svc.RecognizeNowAsync(g));
        }
        finally
        {
            OcrButton.Content = "识别 WeGame 评分";
            OcrButton.IsEnabled = true;
        }
    }

    private void GameGrid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || GameCombo.SelectedItem is not GameResult g) return;
        // 等绑定写回之后再重新计分（编辑过程中不能刷新表格）
        Dispatcher.BeginInvoke(() => _svc.ApplyManualScores(g), DispatcherPriority.Background);
    }

    private void ResetCumulative_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("从现在开始重新累计？（历史对局不会删除）", "LolRank", MessageBoxButton.OKCancel) != MessageBoxResult.OK)
            return;
        _svc.Settings.CumulativeSince = DateTime.Now;
        _svc.SaveSettings();
        RefreshCumulative();
    }

    // ---------- 设置 ----------

    private void LoadSettingsToUi()
    {
        OnlyMayhemBox.IsChecked = _svc.Settings.OnlyMayhem;
        AutoOcrBox.IsChecked = _svc.Settings.OcrAutoSeconds > 0;
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _svc.Settings.OnlyMayhem = OnlyMayhemBox.IsChecked == true;
        _svc.Settings.OcrAutoSeconds = AutoOcrBox.IsChecked == true ? Math.Max(_svc.Settings.OcrAutoSeconds, 180) : 0;
        _svc.SaveSettings();
        Log.Info("设置已保存");
        MessageBox.Show("设置已保存。", "LolRank");
    }

    private void OpenDataDir_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", Store.DataDir) { UseShellExecute = true });

    // ---------- 窗口 / 托盘 ----------

    private void ShowFront()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized) Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            // 关闭窗口 = 缩到托盘，继续监听对局
            e.Cancel = true;
            Hide();
            _tray.ShowBalloonTip(2000, "LolRank", "仍在后台运行，对局结束后会自动弹出。右键托盘图标可退出。", Forms.ToolTipIcon.Info);
            return;
        }
        base.OnClosing(e);
    }

    private void ExitApp()
    {
        _exiting = true;
        _cts.Cancel();
        _tray.Visible = false;
        _tray.Dispose();
        Close();
        Application.Current.Shutdown();
    }
}

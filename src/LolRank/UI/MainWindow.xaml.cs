using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LolRank.Core;
using Forms = System.Windows.Forms;

namespace LolRank.UI;

public partial class MainWindow : Window
{
    private readonly GameService _svc;
    private readonly CancellationTokenSource _cts = new();
    private readonly Forms.NotifyIcon? _tray;
    private ResultCard? _card;
    private GameResult? _current;
    private bool _exiting;
    private DispatcherTimer? _saveBoundsTimer;

    /// <param name="live">false：只用来渲染预览图（不连客户端、不建托盘图标）。</param>
    public MainWindow(GameService? svc = null, bool live = true)
    {
        _svc = svc ?? new GameService();
        InitializeComponent();
        StateChanged += (_, _) => Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        // 小屏（如 1366×768 @125%，可用高度不足 600）时把行高压缩一点，5 个人不用滚动
        SizeChanged += (_, _) =>
        {
            var rowH = ActualHeight < 600 ? 44 : 54;
            GameGrid.RowHeight = rowH;
            CumGrid.RowHeight = rowH;
        };
        FitToWorkArea();

        Log.Line += line => Dispatcher.BeginInvoke(() => AppendLog(line));
        _svc.ResultUpdated += g => Dispatcher.BeginInvoke(() => OnResult(g));
        _svc.ConnectionChanged += _ => Dispatcher.BeginInvoke(UpdateStatus);
        _svc.PhaseChanged += phase => Dispatcher.BeginInvoke(() =>
        {
            // 新的一局开始排队/选英雄时收起上一局的悬浮卡
            if (phase is "Matchmaking" or "ReadyCheck" or "ChampSelect" or "InProgress") _card?.Close();
        });

        LoadSettingsToUi();
        RefreshAll(null);
        // 切到「累计」页时重算一次：程序跨过午夜还开着时，「今天」要跟着变
        Tabs.SelectionChanged += (_, e) => { if (e.Source == Tabs && Tabs.SelectedIndex == 1) RefreshCumulative(); };
        UpdateStatus();

        if (!live) return;

        RestoreBounds_();
        // 移动/缩放停下 1 秒后保存一次位置和大小（被强制结束也不会丢）
        _saveBoundsTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            _saveBoundsTimer!.Stop();
            SaveBounds();
        }, Dispatcher);
        _saveBoundsTimer.Stop();
        LocationChanged += (_, _) => RestartSaveTimer();
        SizeChanged += (_, _) => RestartSaveTimer();
        StateChanged += (_, _) => RestartSaveTimer();

        _tray = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "LolRank",
            Visible = true,
            ContextMenuStrip = new Forms.ContextMenuStrip(),
        };
        _tray.ContextMenuStrip.Items.Add("显示", null, (_, _) => ShowFront());
        _tray.ContextMenuStrip.Items.Add("退出", null, (_, _) => ExitApp());
        _tray.DoubleClick += (_, _) => ShowFront();

        // 连接问题（例如找不到客户端的原因）也会变化，定时刷新一下状态栏
        new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) => UpdateStatus(), Dispatcher).Start();
        _ = _svc.RunAsync(_cts.Token);
        Log.Info($"LolRank 启动，数据目录 {Store.DataDir}");
    }

    /// <summary>托盘图标：从资源里的 .ico 取系统小图标尺寸（通常 16 像素，高 DPI 时 20/24/32）。</summary>
    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/LolRank.ico"));
            using var s = info!.Stream;
            return new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize);
        }
        catch
        {
            return System.Drawing.SystemIcons.Application;
        }
    }

    private void UpdateStatus()
    {
        var lcu = _svc.LcuStatus;
        StatusBar.Text = lcu;
        LcuState.Text = "LoL 客户端：" + lcu;
        ElevateButton.Visibility = _svc.LcuNeedsAdmin ? Visibility.Visible : Visibility.Collapsed;
        StatusDot.Fill = lcu.StartsWith("已连接")
            ? (Brush)FindResource("Gold")
            : (Brush)FindResource("TextMute");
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
        RefreshAll(g.GameId);

        // 自动结算的对局：弹右下角悬浮卡，不打断用户；手动读取的对局切到主窗口
        if (g.GameId == _svc.LastAutoGameId && _svc.Settings.ShowResultCard)
        {
            if (_card == null || !_card.IsLoaded)
            {
                _card = new ResultCard(_svc.Settings, _svc.SaveSettings);
                var gameId = g.GameId;
                _card.DetailsRequested += () =>
                {
                    RefreshAll(gameId);
                    Tabs.SelectedIndex = 0;
                    ShowFront();
                };
                _card.Closed += (_, _) => _card = null;
            }
            _card.ShowGame(g);
        }
        else if (IsVisible)
        {
            Tabs.SelectedIndex = 0;
        }
    }

    private void RefreshAll(long? selectId)
    {
        List<GameResult> games;
        lock (_svc.History) games = _svc.History.Games.OrderByDescending(x => x.Time).ToList();
        var keep = selectId ?? _current?.GameId;
        _current = games.FirstOrDefault(x => x.GameId == keep) ?? games.FirstOrDefault();
        ShowGame(_current);

        HistoryList.SelectionChanged -= HistoryList_SelectionChanged;
        HistoryList.ItemsSource = games;
        HistoryList.SelectedItem = _current;
        HistoryList.SelectionChanged += HistoryList_SelectionChanged;

        RefreshCumulative();
    }

    private void ShowGame(GameResult? g)
    {
        GameGrid.ItemsSource = null;
        EmptyHint.Visibility = g == null ? Visibility.Visible : Visibility.Collapsed;
        if (g == null)
        {
            ResultText.Text = "—";
            Meta1.Text = Meta2.Text = ScoreBadgeText.Text = "";
            ScoreBadge.Visibility = Visibility.Collapsed;
            return;
        }
        GameGrid.ItemsSource = g.Players;
        ResultText.Text = g.ResultText;
        ResultText.Foreground = (Brush)FindResource(g.Win ? "GoldLight" : "Defeat");
        Meta1.Text = g.MetaLine1;
        Meta2.Text = g.MetaLine2;
        ScoreBadge.Visibility = Visibility.Visible;
        ScoreBadgeText.Text = g.ScoreBadge;
        GameStatus.Text = g.ScoresComplete ? "双击评价可修改" : g.WegameStatus;
    }

    private void RefreshCumulative()
    {
        var games = _svc.CumulativeGames().ToList();
        var premadeOnly = _svc.Settings.CumulativePremadeOnly;
        CumGrid.ItemsSource = Scoring.Cumulative(games, premadeOnly);
        var unknown = premadeOnly ? games.Count(g => !g.PartyKnown) : 0;
        CumInfo.Text = $"统计范围：{RangeText()} · 共 {games.Count} 局" + (unknown > 0 ? $"（其中 {unknown} 局没有组队信息，只算你自己）" : "");
        CumEmpty.Visibility = games.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryList.SelectedItem is not GameResult g) return;
        _current = g;
        ShowGame(g);
        Tabs.SelectedIndex = 0;
    }

    private async void LoadLatest_Click(object sender, RoutedEventArgs e)
    {
        ((Button)sender).IsEnabled = false;
        try { await _svc.LoadLatestAsync(force: true); }
        finally { ((Button)sender).IsEnabled = true; }
    }

    private async void Ocr_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not { } g) return;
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
        if (e.EditAction != DataGridEditAction.Commit || _current is not { } g) return;
        // 等绑定写回之后再重新计分（编辑过程中不能刷新表格）
        Dispatcher.BeginInvoke(() => _svc.ApplyManualScores(g), DispatcherPriority.Background);
    }

    private void PremadeOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _svc.Settings.CumulativePremadeOnly = PremadeOnlyBox.IsChecked == true;
        _svc.SaveSettings();
        RefreshCumulative();
    }

    private string RangeText()
    {
        var (from, to) = _svc.CumulativeWindow();
        string D(DateTime d) => d.Year == DateTime.Today.Year ? $"{d:MM-dd}" : $"{d:yyyy-MM-dd}";
        if (from == DateTime.MinValue && to == DateTime.MaxValue) return "全部对局";
        if (from == DateTime.MinValue) return $"{D(to.AddDays(-1))} 及以前";
        if (to == DateTime.MaxValue) return $"{D(from)} 起";
        var last = to.AddDays(-1);
        return from == last ? D(from) : $"{D(from)} ~ {D(last)}";
    }

    private void Range_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string range }) return;
        CustomRangePanel.Visibility = range == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        if (range == "Custom")
        {
            // 第一次打开自定义：默认填本月 1 号到今天
            FromBox.Text = (_svc.Settings.CumulativeFrom ?? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1)).ToString("yyyy-MM-dd");
            ToBox.Text = (_svc.Settings.CumulativeTo ?? DateTime.Today).ToString("yyyy-MM-dd");
            _svc.Settings.CumulativeFrom ??= DateTime.Parse(FromBox.Text);
            _svc.Settings.CumulativeTo ??= DateTime.Parse(ToBox.Text);
        }
        if (!IsLoaded && _svc.Settings.CumulativeRange == range) return;
        _svc.Settings.CumulativeRange = range;
        _svc.SaveSettings();
        RefreshCumulative();
    }

    private void ApplyCustomRange_Click(object sender, RoutedEventArgs e)
    {
        var fmt = new[] { "yyyy-MM-dd", "yyyy-M-d", "yyyy/MM/dd", "yyyy/M/d", "yyyyMMdd" };
        bool Parse(string s, out DateTime d) => DateTime.TryParseExact(s.Trim(), fmt,
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out d);
        if (!Parse(FromBox.Text, out var from) || !Parse(ToBox.Text, out var to))
        {
            CumInfo.Text = "日期格式不对，请填 2026-11-01 这样的格式";
            return;
        }
        if (to < from) (from, to) = (to, from);
        _svc.Settings.CumulativeFrom = from;
        _svc.Settings.CumulativeTo = to;
        _svc.Settings.CumulativeRange = "Custom";
        _svc.SaveSettings();
        FromBox.Text = from.ToString("yyyy-MM-dd");
        ToBox.Text = to.ToString("yyyy-MM-dd");
        RefreshCumulative();
    }

    // ---------- 设置 ----------

    private void LoadSettingsToUi()
    {
        OnlyMayhemBox.IsChecked = _svc.Settings.OnlyMayhem;
        AutoOcrBox.IsChecked = _svc.Settings.OcrAutoSeconds > 0;
        ShowCardBox.IsChecked = _svc.Settings.ShowResultCard;
        PremadeOnlyBox.IsChecked = _svc.Settings.CumulativePremadeOnly;
        foreach (var rb in RangePanel.Children.OfType<RadioButton>())
            if ((string)rb.Tag == _svc.Settings.CumulativeRange) rb.IsChecked = true;
        if (RangePanel.Children.OfType<RadioButton>().All(rb => rb.IsChecked != true))
            ((RadioButton)RangePanel.Children[0]).IsChecked = true;
        CardTopRight.IsChecked = _svc.Settings.CardPosition == "TopRight";
        CardRemember.IsChecked = _svc.Settings.CardPosition == "Remember";
        CardAboveWeGame.IsChecked = CardTopRight.IsChecked != true && CardRemember.IsChecked != true;
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _svc.Settings.OnlyMayhem = OnlyMayhemBox.IsChecked == true;
        _svc.Settings.OcrAutoSeconds = AutoOcrBox.IsChecked == true ? Math.Max(_svc.Settings.OcrAutoSeconds, 180) : 0;
        _svc.Settings.ShowResultCard = ShowCardBox.IsChecked == true;
        _svc.Settings.CardPosition = CardTopRight.IsChecked == true ? "TopRight"
            : CardRemember.IsChecked == true ? "Remember" : "AboveWeGame";
        _svc.SaveSettings();
        Log.Info("设置已保存");
    }

    /// <summary>以管理员身份重新启动自己（WeGame 以管理员权限启动 LoL 时需要）。</summary>
    private void Elevate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var exe = Environment.ProcessPath!;
            _exiting = true;
            _tray?.Dispose();
            App.ReleaseSingleInstance();
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _exiting = false;
            Log.Warn("以管理员身份重启失败（可能取消了 UAC 确认）: " + ex.Message);
        }
    }

    private void OpenDataDir_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", Store.DataDir) { UseShellExecute = true });

    // ---------- 窗口 / 托盘 ----------

    private void RestartSaveTimer()
    {
        if (_saveBoundsTimer == null || !IsLoaded) return;
        _saveBoundsTimer.Stop();
        _saveBoundsTimer.Start();
    }

    /// <summary>窗口不能比屏幕可用区域还大（小分辨率或高缩放比例时）。</summary>
    private void FitToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Min(Width, wa.Width - 16));
        Height = Math.Max(MinHeight, Math.Min(Height, wa.Height - 16));
    }

    /// <summary>恢复上次的位置、大小、最大化状态；位置已不在任何屏幕上时退回屏幕中间。</summary>
    private void RestoreBounds_()
    {
        var s = _svc.Settings;
        if (s is { MainWidth: { } w, MainHeight: { } h } && w >= MinWidth && h >= MinHeight)
        {
            Width = w;
            Height = h;
            FitToWorkArea();
        }
        if (s is { MainLeft: { } l, MainTop: { } t } && IsOnScreen(l, t, Width, Height))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = l;
            Top = t;
        }
        if (s.MainMaximized)
            Loaded += (_, _) => WindowState = WindowState.Maximized;
    }

    /// <summary>标题栏左侧一小块（120×30）落在虚拟屏幕内，才算看得见、拖得动。</summary>
    private static bool IsOnScreen(double left, double top, double width, double height)
    {
        var probe = new Rect(left + 20, top + 4, Math.Max(1, Math.Min(120, width - 40)), 30);
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        return screen.Contains(probe);
    }

    private void SaveBounds()
    {
        if (_saveBoundsTimer == null) return; // 预览模式
        var s = _svc.Settings;
        var b = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (b.IsEmpty || double.IsNaN(b.Left) || b.Width <= 0) return;
        if (WindowState == WindowState.Minimized) return; // 最小化时不改记录
        s.MainLeft = Math.Round(b.Left);
        s.MainTop = Math.Round(b.Top);
        s.MainWidth = Math.Round(b.Width);
        s.MainHeight = Math.Round(b.Height);
        s.MainMaximized = WindowState == WindowState.Maximized;
        _svc.SaveSettings();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        SaveBounds();
        Hide();
    }

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    public void ShowFront()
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
        if (!_exiting && _tray != null)
        {
            // 关闭窗口 = 缩到托盘，继续监听对局
            SaveBounds();
            e.Cancel = true;
            Hide();
            _tray.ShowBalloonTip(2000, "LolRank", "仍在后台运行，对局结束后会自动弹出结算卡。右键托盘图标可退出。", Forms.ToolTipIcon.Info);
            return;
        }
        base.OnClosing(e);
    }

    /// <summary>测试用：直接退出（会保存窗口位置）。</summary>
    public void ExitForTest() => ExitApp();

    private void ExitApp()
    {
        if (IsVisible) SaveBounds();
        _exiting = true;
        _cts.Cancel();
        _card?.Close();
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        Close();
        Application.Current.Shutdown();
    }
}

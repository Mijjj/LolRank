using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using LolRank.Core;
using LolRank.WeGame;
using Microsoft.Web.WebView2.Core;

namespace LolRank.UI;

/// <summary>
/// 内嵌浏览器：扫码登录 WeGame 拿 cookie；同时记录页面调用的 WeGame 接口（请求体 + 响应），
/// 用来核对战绩接口的真实格式。
/// </summary>
public partial class WeGameWindow : Window
{
    private readonly Settings _settings;
    private int _captured;

    public WeGameWindow(Settings settings)
    {
        _settings = settings;
        InitializeComponent();
        AddressBox.Text = settings.WeGameHomeUrl;
        Loaded += async (_, _) => await InitAsync();
    }

    private async Task InitAsync()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Store.PathOf("webview"));
            await Web.EnsureCoreWebView2Async(env);
            Web.CoreWebView2.WebResourceResponseReceived += OnResponse;
            Web.CoreWebView2.SourceChanged += (_, _) => AddressBox.Text = Web.Source?.ToString() ?? "";
            Web.CoreWebView2.Navigate(_settings.WeGameHomeUrl);
        }
        catch (Exception ex)
        {
            StatusText.Text = "WebView2 初始化失败（需要 Edge WebView2 Runtime）：" + ex.Message;
            Log.Warn(StatusText.Text);
        }
    }

    private async void OnResponse(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        var uri = e.Request.Uri;
        if (!uri.Contains("wegame.com.cn", StringComparison.OrdinalIgnoreCase) ||
            !uri.Contains("/api/", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[页面请求] {e.Request.Method} {uri}");
            foreach (var h in e.Request.Headers)
                if (!h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    sb.AppendLine($"  {h.Key}: {h.Value}");
            if (e.Request.Content is { } reqStream)
            {
                using var sr = new StreamReader(reqStream);
                sb.AppendLine("请求体: " + await sr.ReadToEndAsync());
            }
            sb.AppendLine($"--> {e.Response.StatusCode}");
            try
            {
                using var resp = await e.Response.GetContentAsync();
                if (resp != null)
                {
                    using var sr = new StreamReader(resp);
                    var text = await sr.ReadToEndAsync();
                    sb.AppendLine(text.Length > 200_000 ? text[..200_000] : text);
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("(读取响应失败: " + ex.Message + ")");
            }
            Log.Capture(sb.ToString());
            _captured++;
            StatusText.Text = $"已记录 {_captured} 个 WeGame 接口调用（{Store.PathOf("wegame-capture.log")}）。最近: {uri}";
        }
        catch (Exception ex)
        {
            Log.Debug("记录接口失败: " + ex.Message);
        }
    }

    private async Task<bool> SaveCookiesAsync()
    {
        if (Web.CoreWebView2 == null) return false;
        var cookies = await Web.CoreWebView2.CookieManager.GetCookiesAsync("https://www.wegame.com.cn");
        var header = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
        if (cookies.Count == 0) return false;
        WeGameClient.SaveCookies(header);
        var names = string.Join(",", cookies.Select(c => c.Name));
        Log.Info($"已保存 WeGame cookie {cookies.Count} 个: {names}");
        return true;
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (await SaveCookiesAsync())
        {
            Close();
        }
        else
        {
            StatusText.Text = "没有拿到 cookie，请先完成扫码登录。";
        }
    }

    private void Go_Click(object sender, RoutedEventArgs e) => Navigate();

    private void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Navigate();
    }

    private void Navigate()
    {
        var url = AddressBox.Text.Trim();
        if (url.Length == 0 || Web.CoreWebView2 == null) return;
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url = "https://" + url;
        Web.CoreWebView2.Navigate(url);
    }
}

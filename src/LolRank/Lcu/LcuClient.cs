using System.Diagnostics;
using System.Management;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LolRank.Core;

namespace LolRank.Lcu;

/// <summary>
/// 英雄联盟客户端本地 API（LCU）。
/// 国服（WeGame 启动）的 lockfile 是空文件，端口和 token 只在 LeagueClientUx.exe 的命令行参数里：
/// --app-port=xxxx --remoting-auth-token=xxxx
/// </summary>
public sealed partial class LcuClient
{
    private HttpClient? _http;
    private int _pid;
    private string _problem = "";

    public bool Connected => _http != null;
    public int Port { get; private set; }

    /// <summary>大区代码（如 HN1），取自启动参数 --rso_platform_id。</summary>
    public string PlatformId { get; private set; } = "";

    /// <summary>当前未连接的原因（给界面显示）。</summary>
    public string Problem => _problem;

    [GeneratedRegex(@"--app-port=(\d+)")]
    private static partial Regex PortRegex();

    [GeneratedRegex(@"--rso_platform_id=([A-Za-z0-9_]+)")]
    private static partial Regex PlatformRegex();

    [GeneratedRegex(@"--remoting-auth-token=([^""\s]+)")]
    private static partial Regex TokenRegex();

    public bool EnsureConnected()
    {
        if (_http != null)
        {
            if (IsAlive(_pid)) return true;
            Log.Info("LoL 客户端已关闭");
            Disconnect();
        }

        var (cred, problem) = FindCredentials();
        if (cred == null)
        {
            SetProblem(problem);
            return false;
        }

        var (pid, port, token, platform) = cred.Value;
        var handler = new HttpClientHandler
        {
            // LCU 使用自签名证书
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes("riot:" + token)));
        _http = http;
        _pid = pid;
        Port = port;
        PlatformId = platform;
        _problem = "";
        Log.Info($"已连接 LoL 客户端（进程 {pid}，端口 {port}）");
        return true;
    }

    private void SetProblem(string problem)
    {
        if (problem == _problem) return;
        _problem = problem;
        Log.Info(problem);
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static ((int pid, int port, string token, string platform)? cred, string problem) FindCredentials()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'LeagueClientUx.exe'");
            var found = false;
            foreach (var o in searcher.Get())
            {
                found = true;
                using (o)
                {
                    var cmd = o["CommandLine"] as string;
                    var pid = Convert.ToInt32(o["ProcessId"]);
                    if (string.IsNullOrEmpty(cmd)) continue;
                    var port = PortRegex().Match(cmd);
                    var token = TokenRegex().Match(cmd);
                    if (port.Success && token.Success)
                        return ((pid, int.Parse(port.Groups[1].Value), token.Groups[1].Value,
                            PlatformRegex().Match(cmd).Groups[1].Value), "");
                }
            }
            return found
                ? (null, "找到了 LoL 客户端进程，但读不到它的启动参数——请右键 LolRank.exe「以管理员身份运行」")
                : (null, "未检测到 LoL 客户端（LeagueClientUx.exe 没有运行）");
        }
        catch (Exception ex)
        {
            return (null, "查询 LoL 客户端进程失败: " + ex.Message);
        }
    }

    public void Disconnect()
    {
        _http?.Dispose();
        _http = null;
        _pid = 0;
        Port = 0;
    }

    /// <summary>GET 并解析 JSON；非 2xx 返回 null。</summary>
    public async Task<JsonNode?> GetAsync(string path)
    {
        var http = _http ?? throw new InvalidOperationException("未连接 LoL 客户端");
        try
        {
            using var resp = await http.GetAsync(path);
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                Log.Debug($"LCU {path} -> {(int)resp.StatusCode} {(body.Length > 300 ? body[..300] : body)}");
                return null;
            }
            return string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);
        }
        catch (HttpRequestException)
        {
            Disconnect();
            throw;
        }
    }
}

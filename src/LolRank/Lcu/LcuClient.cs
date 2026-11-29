using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using LolRank.Core;

namespace LolRank.Lcu;

/// <summary>
/// 英雄联盟客户端本地 API（LCU）。凭据来自 LeagueClient 目录下的 lockfile：
/// LeagueClient:pid:port:password:https
/// </summary>
public sealed class LcuClient
{
    private HttpClient? _http;
    private string? _lockPath;

    public bool Connected => _http != null;

    public bool EnsureConnected(string? lolDir)
    {
        if (_http != null)
        {
            if (_lockPath != null && File.Exists(_lockPath)) return true;
            Log.Info("LoL 客户端已关闭");
            Disconnect();
        }

        var lockfile = FindLockfile(lolDir);
        if (lockfile == null) return false;
        try
        {
            var parts = ReadShared(lockfile).Trim().Split(':');
            if (parts.Length < 5) return false;
            var port = int.Parse(parts[2]);
            var password = parts[3];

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
                Convert.ToBase64String(Encoding.ASCII.GetBytes("riot:" + password)));
            _http = http;
            _lockPath = lockfile;
            Log.Info($"已连接 LoL 客户端（端口 {port}）");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("读取 lockfile 失败: " + ex.Message);
            return false;
        }
    }

    public void Disconnect()
    {
        _http?.Dispose();
        _http = null;
        _lockPath = null;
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
                Log.Debug($"LCU {path} -> {(int)resp.StatusCode} {Truncate(body)}");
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

    private static string Truncate(string s) => s.Length > 300 ? s[..300] + "…" : s;

    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd();
    }

    private static string? FindLockfile(string? lolDir)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(lolDir))
        {
            candidates.Add(Path.Combine(lolDir, "LeagueClient", "lockfile"));
            candidates.Add(Path.Combine(lolDir, "lockfile"));
        }

        foreach (var name in new[] { "LeagueClientUx", "LeagueClient" })
        foreach (var p in Process.GetProcessesByName(name))
        {
            try
            {
                var exe = p.MainModule?.FileName;
                if (exe != null) candidates.Add(Path.Combine(Path.GetDirectoryName(exe)!, "lockfile"));
            }
            catch
            {
                // 客户端以管理员权限运行时读不到路径，靠下面的常见路径兜底
            }
            finally
            {
                p.Dispose();
            }
        }

        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
            var root = d.RootDirectory.FullName;
            candidates.Add(Path.Combine(root, "WeGameApps", "英雄联盟", "LeagueClient", "lockfile"));
            candidates.Add(Path.Combine(root, "英雄联盟", "LeagueClient", "lockfile"));
            candidates.Add(Path.Combine(root, "Program Files", "英雄联盟", "LeagueClient", "lockfile"));
            candidates.Add(Path.Combine(root, "Program Files (x86)", "英雄联盟", "LeagueClient", "lockfile"));
            candidates.Add(Path.Combine(root, "Riot Games", "League of Legends", "lockfile"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}

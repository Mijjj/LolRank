using System.Diagnostics;
using System.Management;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LolRank.Core;

namespace LolRank.Lcu;

/// <summary>
/// 英雄联盟客户端本地 API（LCU）。
/// 国服（WeGame 启动）的 lockfile 是空文件，端口和 token 只在 LeagueClientUx.exe 的命令行参数里：
/// --app-port=xxxx --remoting-auth-token=xxxx
///
/// 读命令行的方式参考 LeagueAkari（MIT，https://github.com/LeagueAkari/LeagueAkari）：
/// 先用 NtQueryInformationProcess(ProcessCommandLineInformation) —— 只需 PROCESS_QUERY_LIMITED_INFORMATION，
/// 不要求管理员；失败再退回 WMI（WMI 读管理员进程的命令行需要自己也是管理员）。
/// </summary>
public sealed partial class LcuClient
{
    private HttpClient? _http;
    private int _pid;
    private string _token = "";
    private string _problem = "";

    public bool Connected => _http != null;
    public int Port { get; private set; }

    /// <summary>大区代码（如 HN1），取自启动参数 --rso_platform_id。</summary>
    public string PlatformId { get; private set; } = "";

    /// <summary>当前未连接的原因（给界面显示）。</summary>
    public string Problem => _problem;

    /// <summary>找到了客户端进程但读不到启动参数：以管理员身份重启 LolRank 可以解决。</summary>
    public bool NeedsAdmin { get; private set; }

    public static bool IsElevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    [GeneratedRegex(@"--app-port=(\d+)")]
    private static partial Regex PortRegex();

    [GeneratedRegex(@"--rso[_-]platform[_-]id=([A-Za-z0-9_]+)")]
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
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", BasicAuth(token));
        _http = http;
        _pid = pid;
        _token = token;
        Port = port;
        PlatformId = platform;
        _problem = "";
        NeedsAdmin = false;
        Log.Info($"已连接 LoL 客户端（进程 {pid}，端口 {port}，大区 {platform}）");
        return true;
    }

    private static string BasicAuth(string token) => Convert.ToBase64String(Encoding.ASCII.GetBytes("riot:" + token));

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

    private ((int pid, int port, string token, string platform)? cred, string problem) FindCredentials()
    {
        var pids = new List<int>();
        foreach (var p in Process.GetProcessesByName("LeagueClientUx"))
        {
            pids.Add(p.Id);
            p.Dispose();
        }
        if (pids.Count == 0)
        {
            NeedsAdmin = false;
            return (null, "未检测到 LoL 客户端（LeagueClientUx.exe 没有运行）");
        }

        foreach (var pid in pids)
        {
            var cmd = ReadCommandLine(pid) ?? ReadCommandLineWmi(pid);
            if (string.IsNullOrEmpty(cmd)) continue;
            var port = PortRegex().Match(cmd);
            var token = TokenRegex().Match(cmd);
            if (port.Success && token.Success)
                return ((pid, int.Parse(port.Groups[1].Value), token.Groups[1].Value,
                    PlatformRegex().Match(cmd).Groups[1].Value.ToUpperInvariant()), "");
        }

        NeedsAdmin = !IsElevated;
        return (null, NeedsAdmin
            ? "找到了 LoL 客户端，但读不到它的启动参数——点状态栏的「以管理员身份重启」"
            : "找到了 LoL 客户端，但读不到它的启动参数（客户端可能还在启动中）");
    }

    // ---------------- 读进程命令行 ----------------

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60; // Windows 8.1+

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr info, int length, out int returnLength);

    /// <summary>NtQueryInformationProcess 读命令行；只需要 PROCESS_QUERY_LIMITED_INFORMATION。</summary>
    public static string? ReadCommandLine(int pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            NtQueryInformationProcess(h, ProcessCommandLineInformation, IntPtr.Zero, 0, out var len);
            if (len <= 0) return null;
            var buf = Marshal.AllocHGlobal(len);
            try
            {
                if (NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, len, out _) < 0) return null;
                // 返回的是 UNICODE_STRING { ushort Length; ushort MaximumLength; PWSTR Buffer; }
                var byteLen = (ushort)Marshal.ReadInt16(buf);
                var str = Marshal.ReadIntPtr(buf, IntPtr.Size); // x64 上 Buffer 在偏移 8（对齐）
                return byteLen == 0 || str == IntPtr.Zero ? null : Marshal.PtrToStringUni(str, byteLen / 2);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public static string? ReadCommandLineWmi(int pid)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pid}");
            foreach (var o in searcher.Get())
                using (o)
                    if (o["CommandLine"] is string s && s.Length > 0)
                        return s;
        }
        catch { }
        return null;
    }

    // ---------------- HTTP ----------------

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

    // ---------------- WebSocket 事件 ----------------

    /// <summary>
    /// 连上 LCU 的 WAMP WebSocket，订阅一个事件（如 OnJsonApiEvent_lol-gameflow_v1_gameflow-phase），
    /// 每收到一条就回调 (uri, data)。连接断开或取消时返回。
    /// </summary>
    public async Task ListenAsync(string eventName, Action<string, JsonNode?> onEvent, CancellationToken ct)
    {
        if (_http == null) return;
        using var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        ws.Options.SetRequestHeader("Authorization", "Basic " + BasicAuth(_token));
        ws.Options.AddSubProtocol("wamp");
        await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{Port}/"), ct);
        await ws.SendAsync(Encoding.UTF8.GetBytes($"[5, \"{eventName}\"]"), WebSocketMessageType.Text, true, ct);
        Log.Info("已订阅客户端事件推送（WebSocket）");

        var buffer = new byte[64 * 1024];
        var sb = new StringBuilder();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) break;
            sb.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
            if (!r.EndOfMessage) continue;
            var text = sb.ToString();
            sb.Clear();
            if (text.Length == 0) continue;
            try
            {
                // [8, "OnJsonApiEvent_...", { "data": ..., "eventType": "Update", "uri": "/lol-gameflow/v1/gameflow-phase" }]
                if (JsonNode.Parse(text) is JsonArray { Count: >= 3 } arr && J.Int(arr[0]) == 8)
                    onEvent(J.Str(arr[2]?["uri"]) ?? "", arr[2]?["data"]);
            }
            catch (Exception ex)
            {
                Log.Debug("解析 WebSocket 消息失败: " + ex.Message);
            }
        }
    }
}

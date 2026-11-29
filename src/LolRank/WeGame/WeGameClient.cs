using System.Text;
using System.Text.Json.Nodes;
using LolRank.Core;

namespace LolRank.WeGame;

/// <summary>
/// 调 WeGame 战绩接口获取单局各玩家评分。登录 cookie 来自 WeGameWindow（扫码登录）。
/// 接口地址与请求体可在 settings.json 中调整；所有请求/响应原文写入 wegame-capture.log。
/// </summary>
public sealed class WeGameClient
{
    public const string CookieFile = "wegame-cookies.txt";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static readonly string[] ChampKeys =
        { "champion_id", "championId", "championid", "hero_id", "heroId", "champion" };

    private static readonly string[] ScoreKeys =
        { "game_score", "gameScore", "wegame_score", "wegameScore", "battle_score", "battleScore", "score", "rating" };

    public static string LoadCookies()
    {
        var p = Store.PathOf(CookieFile);
        return File.Exists(p) ? File.ReadAllText(p).Trim() : "";
    }

    public static void SaveCookies(string cookieHeader) => File.WriteAllText(Store.PathOf(CookieFile), cookieHeader);

    private static string CookieValue(string header, string name)
    {
        foreach (var part in header.Split(';'))
        {
            var kv = part.Trim().Split('=', 2);
            if (kv.Length == 2 && kv[0] == name) return kv[1];
        }
        return "";
    }

    /// <returns>scores: championId → 评分；status: 状态文字；retry: 是否值得稍后重试。</returns>
    public async Task<(Dictionary<int, double>? scores, string status, bool retry)> GetScoresAsync(GameResult g, Settings s)
    {
        var cookies = LoadCookies();
        if (string.IsNullOrEmpty(cookies))
            return (null, "未登录 WeGame（设置页点「登录 WeGame」扫码）", false);

        var area = s.WeGameAreaId > 0 ? s.WeGameAreaId : AreaMap.Guess(g.PlatformId);
        var body = s.WeGameDetailBody
            .Replace("{gameId}", g.GameId.ToString())
            .Replace("{area}", area.ToString())
            .Replace("{platformId}", g.PlatformId)
            .Replace("{tgp_id}", CookieValue(cookies, "tgp_id"));

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, s.WeGameDetailUrl)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("Cookie", cookies);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.wegame.com.cn/");
            req.Headers.TryAddWithoutValidation("Origin", "https://www.wegame.com.cn");
            req.Headers.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");

            using var resp = await Http.SendAsync(req);
            var text = await resp.Content.ReadAsStringAsync();
            Log.Capture($"POST {s.WeGameDetailUrl}\n{body}\n--> {(int)resp.StatusCode}\n{text}");

            if ((int)resp.StatusCode is 401 or 403)
                return (null, "WeGame 登录已过期，请重新扫码", false);
            if (!resp.IsSuccessStatusCode)
                return (null, $"WeGame 接口返回 HTTP {(int)resp.StatusCode}", true);

            var root = JsonNode.Parse(text);
            var scores = ExtractScores(root);
            if (scores.Count > 0) return (scores, "ok", false);

            var err = J.Str(root?["result"]?["error_message"]) ?? J.Str(root?["result"]?["error_code"]) ?? J.Str(root?["msg"]);
            return (null, "WeGame 暂无该局评分" + (err != null ? $"：{err}" : ""), true);
        }
        catch (Exception ex)
        {
            return (null, "WeGame 请求失败：" + ex.Message, true);
        }
    }

    /// <summary>
    /// 启发式：在响应里找一个对象数组，每个对象带英雄 ID 与评分字段，取匹配数最多的那组。
    /// 大乱斗里每个英雄全场唯一，因此按英雄 ID 与 LCU 数据对齐。
    /// </summary>
    public static Dictionary<int, double> ExtractScores(JsonNode? root)
    {
        var best = new Dictionary<int, double>();

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonArray arr:
                {
                    var found = new Dictionary<int, double>();
                    foreach (var item in arr)
                    {
                        if (item is not JsonObject o) continue;
                        var champ = FindNum(o, ChampKeys, 0);
                        var score = FindNum(o, ScoreKeys, 0);
                        if (champ is > 0.0 && score.HasValue) found[(int)champ.Value] = score.Value;
                    }
                    if (found.Count > best.Count) best = found;
                    foreach (var item in arr) Walk(item);
                    break;
                }
                case JsonObject obj:
                    foreach (var kv in obj) Walk(kv.Value);
                    break;
            }
        }

        Walk(root);
        return best;
    }

    private static double? FindNum(JsonObject o, string[] keys, int depth)
    {
        foreach (var k in keys)
        foreach (var kv in o)
            if (string.Equals(kv.Key, k, StringComparison.OrdinalIgnoreCase) && J.TryNum(kv.Value, out var v))
                return v;
        if (depth >= 1) return null;
        foreach (var kv in o)
            if (kv.Value is JsonObject child && FindNum(child, keys, depth + 1) is { } r)
                return r;
        return null;
    }
}

/// <summary>LCU platformId → WeGame 大区 ID（推测值，实测不符时在设置里手动填写）。</summary>
public static class AreaMap
{
    private static readonly Dictionary<string, int> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HN1"] = 1, ["WT1"] = 2, ["HN2"] = 3, ["HN3"] = 4, ["HN4"] = 5, ["WT2"] = 6, ["HN5"] = 7,
        ["HN6"] = 8, ["WT3"] = 9, ["HN7"] = 10, ["HN8"] = 11, ["WT4"] = 12, ["HN9"] = 13, ["HN10"] = 14,
        ["HN11"] = 15, ["WT5"] = 16, ["HN12"] = 17, ["HN13"] = 18, ["WT6"] = 19, ["EDU1"] = 21, ["HN14"] = 22,
        ["HN15"] = 23, ["HN16"] = 24, ["HN17"] = 25, ["WT7"] = 26, ["HN18"] = 27, ["HN19"] = 30, ["BGP1"] = 31,
        ["BGP2"] = 32,
    };

    public static int Guess(string platformId) => Map.TryGetValue(platformId, out var a) ? a : 0;
}

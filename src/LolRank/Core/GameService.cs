using System.Text.Json.Nodes;
using LolRank.Lcu;
using LolRank.WeGame;

namespace LolRank.Core;

/// <summary>监听对局阶段，结算后读取伤害与 WeGame 评分并计分。</summary>
public sealed class GameService
{
    private readonly LcuClient _lcu = new();
    private readonly WeGameClient _wegame = new();
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly HashSet<long> _wegameFetching = new();
    private Dictionary<int, string>? _champNames;
    private string? _lastPhase;

    public Settings Settings { get; }
    public History History { get; }

    /// <summary>某局结果新增或更新（可能在后台线程触发）。</summary>
    public event Action<GameResult>? ResultUpdated;

    /// <summary>LCU 连接状态变化。</summary>
    public event Action<bool>? ConnectionChanged;

    public GameService()
    {
        Settings = Store.Load<Settings>("settings.json");
        History = Store.Load<History>("history.json");
        SaveSettings();
    }

    public void SaveSettings() => Store.Save("settings.json", Settings);

    private void SaveHistory()
    {
        lock (History) Store.Save("history.json", History);
    }

    public IEnumerable<GameResult> CumulativeGames()
    {
        lock (History) return History.Games.Where(g => g.Time >= Settings.CumulativeSince).ToList();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var wasConnected = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var connected = _lcu.EnsureConnected(Settings.LolDir);
                if (connected != wasConnected) ConnectionChanged?.Invoke(connected);
                wasConnected = connected;

                if (connected)
                {
                    var phase = J.Str(await _lcu.GetAsync("/lol-gameflow/v1/gameflow-phase"));
                    if (phase != _lastPhase)
                    {
                        Log.Info($"客户端阶段: {_lastPhase ?? "-"} → {phase}");
                        _lastPhase = phase;
                        if (phase == "EndOfGame") _ = HandleEndOfGameAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug("轮询异常: " + ex.Message);
            }

            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task HandleEndOfGameAsync()
    {
        try
        {
            var eog = await _lcu.GetAsync("/lol-end-of-game/v1/eog-stats-block");
            var gameId = J.Long(eog?["gameId"]);
            if (gameId is null or 0)
            {
                Log.Warn("结算数据里没有 gameId，改读最近一局战绩");
                await LoadLatestAsync(force: false);
                return;
            }
            await LoadGameAsync(gameId.Value, eog, force: false);
        }
        catch (Exception ex)
        {
            Log.Warn("处理结算失败: " + ex.Message);
        }
    }

    /// <summary>手动读取最近一局（不做模式过滤，方便测试）。</summary>
    public async Task LoadLatestAsync(bool force)
    {
        if (!_lcu.EnsureConnected(Settings.LolDir))
        {
            Log.Warn("未检测到 LoL 客户端");
            return;
        }
        var list = await _lcu.GetAsync("/lol-match-history/v1/products/lol/current-summoner/matches?begIndex=0&endIndex=0");
        var gameId = J.Long(list?["games"]?["games"]?[0]?["gameId"]);
        if (gameId == null)
        {
            Log.Warn("战绩列表为空");
            return;
        }
        await LoadGameAsync(gameId.Value, null, force);
    }

    private async Task LoadGameAsync(long gameId, JsonNode? eog, bool force)
    {
        await _loadLock.WaitAsync();
        try
        {
            GameResult? existing;
            lock (History) existing = History.Games.FirstOrDefault(g => g.GameId == gameId);
            if (existing != null)
            {
                Log.Info($"对局 {gameId} 已记录");
                ResultUpdated?.Invoke(existing);
                if (existing.Players.Any(p => p.WegameScore == null)) _ = FetchWegameLoopAsync(existing);
                return;
            }

            var me = await _lcu.GetAsync("/lol-summoner/v1/current-summoner");
            var myPuuid = J.Str(me?["puuid"]) ?? "";
            var platformId = J.Str(await _lcu.GetAsync("/lol-platform-config/v1/namespaces/LoginDataPacket/platformId")) ?? "";
            await EnsureChampionNamesAsync();

            GameResult? result = null;
            for (var attempt = 0; attempt < 6 && result == null; attempt++)
            {
                if (attempt > 0) await Task.Delay(5000);
                var detail = await _lcu.GetAsync($"/lol-match-history/v1/games/{gameId}");
                if (detail != null) result = ParseMatchHistory(detail, myPuuid);
            }
            if (result == null && eog != null)
            {
                Log.Info("战绩详情暂不可用，改用结算面板数据");
                result = ParseEog(eog, myPuuid);
            }
            if (result == null)
            {
                Log.Warn($"无法解析对局 {gameId}");
                return;
            }

            result.PlatformId = platformId;
            Log.Info($"对局 {gameId}：队列 {result.QueueId}，大区 {platformId}，我方 {result.Players.Count} 人");

            if (!force && Settings.OnlyMayhem && !Settings.MayhemQueueIds.Contains(result.QueueId))
            {
                Log.Info($"队列 {result.QueueId} 不是海克斯大乱斗，跳过（可在设置里关闭过滤，或手动读取）");
                return;
            }

            Scoring.Apply(result);
            lock (History) History.Games.Add(result);
            SaveHistory();
            ResultUpdated?.Invoke(result);
            _ = FetchWegameLoopAsync(result);
        }
        catch (Exception ex)
        {
            Log.Warn($"读取对局 {gameId} 失败: {ex.Message}");
        }
        finally
        {
            _loadLock.Release();
        }
    }

    /// <summary>手动重新获取某局的 WeGame 评分。</summary>
    public void RefetchWegame(GameResult g) => _ = FetchWegameLoopAsync(g, maxAttempts: 1);

    private async Task FetchWegameLoopAsync(GameResult g, int maxAttempts = 12)
    {
        lock (_wegameFetching)
            if (!_wegameFetching.Add(g.GameId)) return;
        try
        {
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                var (scores, status, retry) = await _wegame.GetScoresAsync(g, Settings);
                if (scores is { Count: > 0 })
                {
                    var matched = 0;
                    foreach (var p in g.Players)
                        if (scores.TryGetValue(p.ChampionId, out var s)) { p.WegameScore = s; matched++; }
                    status = matched == g.Players.Count ? "WeGame 评分已获取" : $"WeGame 评分只匹配到 {matched}/{g.Players.Count} 人";
                    g.WegameStatus = status;
                    Log.Info($"对局 {g.GameId}: {status}");
                    Scoring.Apply(g);
                    SaveHistory();
                    ResultUpdated?.Invoke(g);
                    if (matched > 0) return;
                }
                else
                {
                    g.WegameStatus = status + (retry && attempt < maxAttempts ? $"（第 {attempt} 次，稍后重试）" : "");
                    Log.Info($"对局 {g.GameId}: {g.WegameStatus}");
                    ResultUpdated?.Invoke(g);
                }
                if (!retry || attempt == maxAttempts) break;
                await Task.Delay(TimeSpan.FromSeconds(15));
            }
            SaveHistory();
        }
        finally
        {
            lock (_wegameFetching) _wegameFetching.Remove(g.GameId);
        }
    }

    private async Task EnsureChampionNamesAsync()
    {
        if (_champNames != null) return;
        var arr = await _lcu.GetAsync("/lol-game-data/assets/v1/champion-summary.json") as JsonArray;
        if (arr == null) return;
        var map = new Dictionary<int, string>();
        foreach (var c in arr)
        {
            var id = J.Int(c?["id"]);
            var name = J.Str(c?["name"]);
            if (id is > 0 && name != null) map[id.Value] = name;
        }
        _champNames = map;
    }

    private string ChampName(int id) =>
        _champNames != null && _champNames.TryGetValue(id, out var n) ? n : $"#{id}";

    private static string PlayerName(JsonNode? player)
    {
        var gameName = J.Str(player?["gameName"]) ?? J.Str(player?["riotIdGameName"]);
        var tag = J.Str(player?["tagLine"]) ?? J.Str(player?["riotIdTagLine"]);
        if (!string.IsNullOrEmpty(gameName))
            return string.IsNullOrEmpty(tag) ? gameName : $"{gameName}#{tag}";
        return J.Str(player?["summonerName"]) ?? "?";
    }

    /// <summary>解析 /lol-match-history/v1/games/{id}。</summary>
    private GameResult? ParseMatchHistory(JsonNode g, string myPuuid)
    {
        if (g["participants"] is not JsonArray parts || g["participantIdentities"] is not JsonArray ids) return null;

        var players = new Dictionary<int, JsonNode?>();
        foreach (var i in ids)
        {
            var pid = J.Int(i?["participantId"]);
            if (pid != null) players[pid.Value] = i?["player"];
        }

        int? myTeam = null;
        foreach (var p in parts)
        {
            var pid = J.Int(p?["participantId"]) ?? -1;
            if (players.TryGetValue(pid, out var pl) && J.Str(pl?["puuid"]) == myPuuid)
                myTeam = J.Int(p?["teamId"]);
        }
        if (myTeam == null)
        {
            Log.Warn("战绩详情里找不到自己（puuid 不匹配）");
            return null;
        }

        var result = new GameResult
        {
            GameId = J.Long(g["gameId"]) ?? 0,
            QueueId = J.Int(g["queueId"]) ?? 0,
            Time = J.Long(g["gameCreation"]) is { } ms
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime
                : DateTime.Now,
        };
        foreach (var p in parts)
        {
            if (J.Int(p?["teamId"]) != myTeam) continue;
            var pid = J.Int(p?["participantId"]) ?? -1;
            players.TryGetValue(pid, out var pl);
            var champ = J.Int(p?["championId"]) ?? 0;
            var stats = p?["stats"];
            result.Win = J.Bool(stats?["win"]) ?? result.Win;
            result.Players.Add(new PlayerRow
            {
                Puuid = J.Str(pl?["puuid"]) ?? "",
                Name = PlayerName(pl),
                ChampionId = champ,
                Champion = ChampName(champ),
                Damage = J.Long(stats?["totalDamageDealtToChampions"]) ?? 0,
                IsMe = J.Str(pl?["puuid"]) == myPuuid,
            });
        }
        return result.Players.Count > 0 ? result : null;
    }

    /// <summary>解析 /lol-end-of-game/v1/eog-stats-block（兜底）。</summary>
    private GameResult? ParseEog(JsonNode eog, string myPuuid)
    {
        if (eog["teams"] is not JsonArray teams) return null;
        JsonNode? myTeam = teams.FirstOrDefault(t => J.Bool(t?["isPlayerTeam"]) == true)
                           ?? teams.FirstOrDefault(t => t?["players"] is JsonArray ps &&
                                                        ps.Any(p => J.Str(p?["puuid"]) == myPuuid));
        if (myTeam?["players"] is not JsonArray players) return null;

        var result = new GameResult
        {
            GameId = J.Long(eog["gameId"]) ?? 0,
            QueueId = J.Int(eog["queueId"]) ?? J.Int(eog["queue"]?["id"]) ?? 0,
            Time = DateTime.Now,
            Win = J.Bool(myTeam["isWinningTeam"]) ?? false,
        };
        foreach (var p in players)
        {
            var champ = J.Int(p?["championId"]) ?? 0;
            result.Players.Add(new PlayerRow
            {
                Puuid = J.Str(p?["puuid"]) ?? "",
                Name = PlayerName(p),
                ChampionId = champ,
                Champion = ChampName(champ),
                Damage = J.Long(p?["stats"]?["TOTAL_DAMAGE_DEALT_TO_CHAMPIONS"]) ?? 0,
                IsMe = J.Str(p?["puuid"]) == myPuuid,
            });
        }
        return result.Players.Count > 0 ? result : null;
    }
}

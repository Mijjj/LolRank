using System.Text.Json.Nodes;
using LolRank.Lcu;
using System.Text.RegularExpressions;
using LolRank.Ocr;

namespace LolRank.Core;

/// <summary>监听对局阶段，结算后读取伤害与 WeGame 评分并计分。</summary>
public sealed class GameService
{
    private readonly LcuClient _lcu = new();
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly HashSet<long> _ocrRunning = new();
    private readonly SemaphoreSlim _ocrLock = new(1, 1);
    private Dictionary<int, string>? _champNames;
    private string? _lastPhase;
    /// <summary>gameId → 和我组队的 puuid（含自己），来自 gameflow session 的 teamParticipantId。</summary>
    private readonly Dictionary<long, HashSet<string>> _partyByGame = new();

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
        foreach (var g in History.Games) Scoring.Apply(g); // 伤害条比例等显示字段不落盘，载入后重算
        // 旧版默认正则会把 “54.8k” 里的 54.8 当成评分
        if (Settings.ScorePattern == @"(?<![\d.])(\d{1,2}\.\d{1,2})(?![\d.%])")
            Settings.ScorePattern = Settings.DefaultScorePattern;
        SaveSettings();
    }

    public void SaveSettings() => Store.Save("settings.json", Settings);

    private void SaveHistory()
    {
        lock (History) Store.Save("history.json", History);
    }

    /// <summary>客户端阶段变化（如 EndOfGame → Lobby），可能在后台线程触发。</summary>
    public event Action<string?>? PhaseChanged;

    /// <summary>最近一次对局结束时自动读取的对局 ID（用来决定是否弹出结算悬浮卡）。</summary>
    public long LastAutoGameId { get; private set; }

    /// <summary>LoL 客户端连接状态文字。</summary>
    public string LcuStatus => _lcu.Connected ? $"已连接 LoL 客户端（端口 {_lcu.Port}）" : (_lcu.Problem.Length > 0 ? _lcu.Problem : "正在查找 LoL 客户端…");

    /// <summary>累计榜的时间窗口 [from, to)，按自然日（00:00）划分。</summary>
    public (DateTime from, DateTime to) CumulativeWindow()
    {
        var today = DateTime.Today;
        return Settings.CumulativeRange switch
        {
            "Yesterday" => (today.AddDays(-1), today),
            "Last7" => (today.AddDays(-6), today.AddDays(1)),
            "Last30" => (today.AddDays(-29), today.AddDays(1)),
            "All" => (DateTime.MinValue, DateTime.MaxValue),
            "Custom" => (Settings.CumulativeFrom?.Date ?? DateTime.MinValue,
                         Settings.CumulativeTo?.Date.AddDays(1) ?? DateTime.MaxValue),
            _ => (today, today.AddDays(1)),
        };
    }

    public IEnumerable<GameResult> CumulativeGames()
    {
        var (from, to) = CumulativeWindow();
        lock (History) return History.Games.Where(g => g.Time >= from && g.Time < to).ToList();
    }

    /// <summary>找到了客户端但读不到启动参数，需要以管理员身份重启。</summary>
    public bool LcuNeedsAdmin => _lcu.NeedsAdmin;

    /// <summary>
    /// 主循环：每 2 秒确认一次客户端连接。阶段变化优先靠 WebSocket 事件推送（参考 LeagueAkari），
    /// WebSocket 没连上时退回到 HTTP 查询，连上后每 15 秒再用 HTTP 校对一次，防止漏事件。
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var wasConnected = false;
        Task? wsTask = null;
        var lastPoll = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var connected = _lcu.EnsureConnected();
                if (connected != wasConnected) ConnectionChanged?.Invoke(connected);
                wasConnected = connected;

                if (connected)
                {
                    if (wsTask == null || wsTask.IsCompleted)
                    {
                        if (wsTask is { IsFaulted: true }) Log.Debug("WebSocket 断开: " + wsTask.Exception?.GetBaseException().Message);
                        wsTask = _lcu.ListenAsync("OnJsonApiEvent_lol-gameflow_v1_gameflow-phase",
                            (uri, data) => { if (uri == "/lol-gameflow/v1/gameflow-phase") OnPhase(J.Str(data)); }, ct);
                        lastPoll = DateTime.MinValue; // 刚连上先用 HTTP 读一次当前阶段
                    }
                    var wsAlive = !wsTask.IsCompleted;
                    if (!wsAlive || DateTime.Now - lastPoll > TimeSpan.FromSeconds(15))
                    {
                        lastPoll = DateTime.Now;
                        OnPhase(J.Str(await _lcu.GetAsync("/lol-gameflow/v1/gameflow-phase")));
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

    private readonly object _phaseLock = new();

    private void OnPhase(string? phase)
    {
        if (phase == null) return;
        lock (_phaseLock)
        {
            if (phase == _lastPhase) return;
            Log.Info($"客户端阶段: {_lastPhase ?? "-"} → {phase}");
            _lastPhase = phase;
        }
        PhaseChanged?.Invoke(phase);
        if (phase == "InProgress") _ = CapturePartyAsync(); // 对局开始时先记一份，结算时再读一次
        if (phase == "EndOfGame") _ = HandleEndOfGameAsync();
    }

    /// <summary>
    /// 从 /lol-gameflow/v1/session 读组队信息：同一支队伍里 teamParticipantId 相同的玩家是一起排进来的
    /// （单排的人各自一个编号）。对局中和结算阶段都能读到。思路参考 LeagueAkari。
    /// </summary>
    private async Task CapturePartyAsync()
    {
        try
        {
            if (!_lcu.Connected) return;
            var session = await _lcu.GetAsync("/lol-gameflow/v1/session");
            var data = session?["gameData"];
            var gameId = J.Long(data?["gameId"]);
            if (gameId is null or 0) return;
            var me = J.Str((await _lcu.GetAsync("/lol-summoner/v1/current-summoner"))?["puuid"]);
            if (me == null) return;
            foreach (var teamKey in new[] { "teamOne", "teamTwo" })
            {
                if (data?[teamKey] is not JsonArray team) continue;
                var mine = team.FirstOrDefault(p => J.Str(p?["puuid"]) == me);
                if (mine == null) continue;
                var tpid = J.Long(mine["teamParticipantId"]);
                var party = new HashSet<string> { me };
                if (tpid is > 0)
                    foreach (var p in team)
                        if (J.Long(p?["teamParticipantId"]) == tpid && J.Str(p?["puuid"]) is { } id)
                            party.Add(id);
                lock (_partyByGame) _partyByGame[gameId.Value] = party;
                Log.Info($"对局 {gameId}：{(party.Count > 1 ? $"组队 {party.Count} 人" : "单排")}");
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Debug("读取组队信息失败: " + ex.Message);
        }
    }

    /// <summary>把组队信息写进对局记录；有变化返回 true。</summary>
    private bool ApplyParty(GameResult g)
    {
        HashSet<string>? party;
        lock (_partyByGame) _partyByGame.TryGetValue(g.GameId, out party);
        if (party == null || g.PartyKnown) return false;
        foreach (var p in g.Players) p.IsPremade = p.IsMe || party.Contains(p.Puuid);
        g.PartyKnown = true;
        return true;
    }

    private async Task HandleEndOfGameAsync()
    {
        try
        {
            await CapturePartyAsync();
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
        if (!_lcu.EnsureConnected())
        {
            Log.Warn(_lcu.Problem);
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
        if (!force) LastAutoGameId = gameId;
        await _loadLock.WaitAsync();
        try
        {
            GameResult? existing;
            lock (History) existing = History.Games.FirstOrDefault(g => g.GameId == gameId);
            if (existing != null)
            {
                Log.Info($"对局 {gameId} 已记录");
                if (!existing.PartyKnown) await CapturePartyAsync(); // 老记录：客户端还停在这局时补上组队信息
                if (ApplyParty(existing)) SaveHistory();
                ResultUpdated?.Invoke(existing);
                // 结算阶段才打开（或重启了）LolRank：刚结束、评分不全的对局也自动识别
                if (!force && Settings.OcrAutoSeconds > 0 && existing.Players.Any(p => p.WegameScore == null)
                    && DateTime.Now - existing.Time < TimeSpan.FromMinutes(40))
                    _ = AutoOcrAsync(existing);

                return;
            }

            var me = await _lcu.GetAsync("/lol-summoner/v1/current-summoner");
            var myPuuid = J.Str(me?["puuid"]) ?? "";
            var platformId = _lcu.PlatformId;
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
            if (force) await CapturePartyAsync(); // 手动读取：如果客户端还停在这局的结算页，也能拿到组队信息
            ApplyParty(result);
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
            if (!force && Settings.OcrAutoSeconds > 0) _ = AutoOcrAsync(result);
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

    /// <summary>表格里手动改了评分后重新计分。</summary>
    public void ApplyManualScores(GameResult g)
    {
        g.WegameStatus = "评分已手动修改";
        Scoring.Apply(g);
        SaveHistory();
        ResultUpdated?.Invoke(g);
    }

    /// <summary>手动触发：立即截图 WeGame 窗口（以及整个屏幕）识别评分。</summary>
    public async Task<string> RecognizeNowAsync(GameResult g)
    {
        var r = await RecognizeOnceAsync(g, includeScreen: true);
        if (r == null) return g.WegameStatus;
        ApplyScores(g, r.Scores, final: true);
        return g.WegameStatus;
    }

    /// <summary>对局结束后在一段时间内反复识别 WeGame 窗口，直到 5 人全部识别出来。</summary>
    private async Task AutoOcrAsync(GameResult g)
    {
        lock (_ocrRunning)
            if (!_ocrRunning.Add(g.GameId)) return;
        try
        {
            g.WegameStatus = "等待 WeGame 战绩页（打开这局的详情页即可自动识别）…";
            ResultUpdated?.Invoke(g);
            var deadline = DateTime.Now.AddSeconds(Settings.OcrAutoSeconds);
            Dictionary<int, double> best = new();
            var first = true;
            while (DateTime.Now < deadline)
            {
                // 结算弹窗通常马上出现：第一次 2 秒后就识别，之后每 8 秒一次（一次 OCR 要几秒）
                await Task.Delay(first ? 2000 : 8000);
                first = false;
                if (g.WegameStatus == "评分已手动修改") return;
                var r = await RecognizeOnceAsync(g, includeScreen: false);
                if (r == null) continue;
                // 多次识别的结果取并集：每次可能各漏掉不同的人
                var before = best.Count;
                foreach (var kv in r.Scores) best.TryAdd(kv.Key, kv.Value);
                if (best.Count > before) ApplyScores(g, best, final: false);
                if (best.Count >= g.Players.Count) break;
            }
            ApplyScores(g, best, final: true);
        }
        finally
        {
            lock (_ocrRunning) _ocrRunning.Remove(g.GameId);
        }
    }

    private async Task<WeGameOcr.MatchResult?> RecognizeOnceAsync(GameResult g, bool includeScreen)
    {
        await _ocrLock.WaitAsync();
        try
        {
            var pattern = new Regex(Settings.ScorePattern);
            var r = await WeGameOcr.RecognizeAsync(g, pattern, includeScreen);
            Log.Debug($"OCR 对局 {g.GameId}: 匹配 {r.Scores.Count} 人");
            return r;
        }
        catch (Exception ex)
        {
            g.WegameStatus = "OCR 失败：" + ex.Message;
            Log.Warn(g.WegameStatus);
            ResultUpdated?.Invoke(g);
            return null;
        }
        finally
        {
            _ocrLock.Release();
        }
    }

    private void ApplyScores(GameResult g, Dictionary<int, double> scores, bool final)
    {
        var matched = 0;
        foreach (var p in g.Players)
            if (scores.TryGetValue(p.ChampionId, out var s)) { p.WegameScore = s; matched++; }

        if (matched == 0)
        {
            if (!final) return;
            if (g.Players.Any(p => p.WegameScore != null)) return; // 保留之前的结果
            g.WegameStatus = "没识别到 WeGame 评分：打开 WeGame 这局的战绩详情页后点「识别 WeGame 评分」，或在表格里直接填写";
        }
        else
        {
            g.WegameStatus = matched == g.Players.Count
                ? "WeGame 评分已识别（有误可双击评分格修改）"
                : $"WeGame 评分识别到 {matched}/{g.Players.Count} 人，缺的可以双击评分格补填";
        }
        Log.Info($"对局 {g.GameId}: {g.WegameStatus}");
        Scoring.Apply(g);
        SaveHistory();
        ResultUpdated?.Invoke(g);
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
            DurationSec = J.Int(g["gameDuration"]) ?? 0,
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
            DurationSec = J.Int(eog["gameLength"]) ?? 0,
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

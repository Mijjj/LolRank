using System.Text.Json.Serialization;

namespace LolRank.Core;

public sealed class Settings
{
    /// <summary>英雄联盟安装目录（含 LeagueClient 子目录），留空则自动查找。</summary>
    public string LolDir { get; set; } = "";

    /// <summary>只统计海克斯大乱斗。</summary>
    public bool OnlyMayhem { get; set; } = true;

    /// <summary>海克斯大乱斗的队列 ID（以实测为准，可在 settings.json 修改）。</summary>
    public List<int> MayhemQueueIds { get; set; } = new() { 2400 };

    /// <summary>WeGame 大区 ID，0 表示按 LCU platformId 自动推断。</summary>
    public int WeGameAreaId { get; set; } = 0;

    public string WeGameHomeUrl { get; set; } = "https://www.wegame.com.cn/";

    public string WeGameDetailUrl { get; set; } =
        "https://www.wegame.com.cn/api/v1/wegame.pallas.game.LolBattle/GetBattleDetail";

    /// <summary>请求体模板。占位符：{gameId} {area} {platformId} {tgp_id}</summary>
    public string WeGameDetailBody { get; set; } =
        "{\"account_type\":2,\"id\":\"{tgp_id}\",\"area\":{area},\"game_id\":\"{gameId}\",\"from_src\":\"lol_helper\"}";

    /// <summary>累计榜从这个时间之后的对局开始算。</summary>
    public DateTime CumulativeSince { get; set; } = DateTime.MinValue;
}

public sealed class PlayerRow
{
    public string Puuid { get; set; } = "";
    public string Name { get; set; } = "";
    public int ChampionId { get; set; }
    public string Champion { get; set; } = "";
    public long Damage { get; set; }
    public double? WegameScore { get; set; }
    public int DamagePoints { get; set; }
    public int WegamePoints { get; set; }
    public int Rank { get; set; }
    public bool IsMe { get; set; }

    [JsonIgnore] public int Total => DamagePoints + WegamePoints;
    [JsonIgnore] public string WegameScoreText => WegameScore?.ToString("0.##") ?? "—";
    [JsonIgnore] public string DisplayName => IsMe ? Name + "（我）" : Name;
}

public sealed class GameResult
{
    public long GameId { get; set; }
    public int QueueId { get; set; }
    public string PlatformId { get; set; } = "";
    public DateTime Time { get; set; }
    public bool Win { get; set; }
    public List<PlayerRow> Players { get; set; } = new();
    public string WegameStatus { get; set; } = "";

    [JsonIgnore]
    public string Display => $"{Time:MM-dd HH:mm}  {(Win ? "胜" : "负")}  #{GameId}";
}

public sealed class History
{
    public List<GameResult> Games { get; set; } = new();
}

public sealed class CumulativeRow
{
    public int Rank { get; set; }
    public string Name { get; set; } = "";
    public int Games { get; set; }
    public int Total { get; set; }
    public string Average => Games == 0 ? "—" : ((double)Total / Games).ToString("0.0");
}

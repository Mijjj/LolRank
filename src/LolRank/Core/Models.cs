using System.Text.Json.Serialization;

namespace LolRank.Core;

public sealed class Settings
{
    /// <summary>只统计海克斯大乱斗。</summary>
    public bool OnlyMayhem { get; set; } = true;

    /// <summary>海克斯大乱斗的队列 ID（实测国服为 2400，gameMode=KIWI）。</summary>
    public List<int> MayhemQueueIds { get; set; } = new() { 2400 };

    /// <summary>对局结束后自动 OCR WeGame 窗口的时长（秒），0 表示不自动识别。</summary>
    public int OcrAutoSeconds { get; set; } = 180;

    /// <summary>OCR 文本中评分的正则（第 1 个分组为数值）。</summary>
    public string ScorePattern { get; set; } = DefaultScorePattern;

    public const string DefaultScorePattern = @"(?<![\d.])(\d{1,2}\.\d{1,2})(?![\d.%kK万wW])";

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
    /// <summary>表格里可编辑的评分（手动补录 / 修正 OCR）。空 = 无评分。</summary>
    [JsonIgnore]
    public string WegameScoreText
    {
        get => WegameScore?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        set => WegameScore = double.TryParse(value?.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }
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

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

    /// <summary>对局结束后在右下角弹出结算悬浮卡。</summary>
    public bool ShowResultCard { get; set; } = true;

    /// <summary>悬浮卡位置：AboveWeGame（WeGame 评分弹窗上方）/ TopRight（桌面右上角）/ Remember（记住拖动后的位置）。</summary>
    public string CardPosition { get; set; } = "AboveWeGame";
    public double? CardLeft { get; set; }
    public double? CardTop { get; set; }

    /// <summary>主窗口上次的位置和大小（非最大化时的值）。</summary>
    public double? MainLeft { get; set; }
    public double? MainTop { get; set; }
    public double? MainWidth { get; set; }
    public double? MainHeight { get; set; }
    public bool MainMaximized { get; set; }

    /// <summary>累计榜只统计组队队友（和自己）。</summary>
    public bool CumulativePremadeOnly { get; set; }

    /// <summary>累计榜时间范围：Today / Yesterday / Last7 / Last30 / All / Custom。</summary>
    public string CumulativeRange { get; set; } = "Today";

    /// <summary>自定义范围的起止日期（含两端，按对局开始时间算）。</summary>
    public DateTime? CumulativeFrom { get; set; }
    public DateTime? CumulativeTo { get; set; }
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
    /// <summary>和我组队（同一个 teamParticipantId）。</summary>
    public bool IsPremade { get; set; }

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

    // ----- 界面显示用 -----
    /// <summary>不带 #tag 的名字。</summary>
    [JsonIgnore] public string ShortName => Name.Split('#')[0] + (IsMe ? "（我）" : "");
    /// <summary>界面上显示「组队」标记：组队的队友（不含自己）。</summary>
    [JsonIgnore] public bool ShowPremadeTag => IsPremade && !IsMe;
    [JsonIgnore] public string ScoreDisplay => WegameScore?.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) ?? "—";
    [JsonIgnore] public string PointsText => $"{DamagePoints} + {WegamePoints}";
    [JsonIgnore] public string DamageShort => (Damage / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "k";
    /// <summary>伤害相对本队最高值的比例（0~1），由 Scoring.Apply 计算。</summary>
    [JsonIgnore] public double DamageRatio { get; set; }
    [JsonIgnore] public double DamageBarWidth => Math.Round(110 * DamageRatio);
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
    /// <summary>对局时长（秒）。</summary>
    public int DurationSec { get; set; }
    /// <summary>是否读到了组队信息（老记录没有）。</summary>
    public bool PartyKnown { get; set; }

    [JsonIgnore]
    public string Display => $"{Time:MM-dd HH:mm}  {(Win ? "胜" : "负")}  #{GameId}";

    // ----- 界面显示用 -----
    [JsonIgnore] public string ResultText => Win ? "胜利" : "失败";
    [JsonIgnore] public string ModeName => QueueId == 2400 ? "海克斯大乱斗" : $"队列 {QueueId}";
    [JsonIgnore] public string DurationText => DurationSec > 0 ? $"{DurationSec / 60} 分钟" : "";
    [JsonIgnore] public string ServerName => PlatformNames.Name(PlatformId);
    [JsonIgnore]
    public string MetaLine1 => string.Join(" · ", new[] { $"{Time:MM-dd HH:mm}", ModeName, DurationText }.Where(s => s.Length > 0));
    [JsonIgnore] public int PartySize => Players.Count(p => p.IsPremade);
    [JsonIgnore] public string PartyText => !PartyKnown ? "" : PartySize > 1 ? $"组队 {PartySize} 人" : "单排";
    [JsonIgnore]
    public string MetaLine2 => string.Join(" · ", new[] { ServerName, PartyText, $"对局 #{GameId}" }.Where(s => s.Length > 0));
    [JsonIgnore] public int ScoredCount => Players.Count(p => p.WegameScore != null);
    [JsonIgnore]
    public string ScoreBadge => ScoredCount == Players.Count && Players.Count > 0
        ? $"✓ WeGame 评分已识别 {ScoredCount}/{Players.Count}"
        : $"WeGame 评分 {ScoredCount}/{Players.Count}";
    [JsonIgnore] public bool ScoresComplete => ScoredCount == Players.Count && Players.Count > 0;
    [JsonIgnore]
    public string TopLine => string.Join("  ", Players.OrderBy(p => p.Rank).Take(3).Select(p => $"{p.Rank}.{p.Name.Split('#')[0]}"));
    [JsonIgnore] public string ShortMeta => $"{Time:MM-dd HH:mm} · {ModeName}";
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

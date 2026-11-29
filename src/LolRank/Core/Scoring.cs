namespace LolRank.Core;

public static class Scoring
{
    /// <summary>第一名得分（第二名少 1 分，以此类推）。</summary>
    public const int TopPoints = 5;

    /// <summary>按伤害、WeGame 评分分别赋分并计算总分排名。数值相同的玩家拿同样的分。</summary>
    public static void Apply(GameResult g)
    {
        AssignPoints(g.Players, p => p.Damage, (p, v) => p.DamagePoints = v);
        var maxDamage = g.Players.Count == 0 ? 0 : g.Players.Max(p => p.Damage);
        foreach (var p in g.Players) p.DamageRatio = maxDamage > 0 ? (double)p.Damage / maxDamage : 0;
        AssignPoints(g.Players, p => p.WegameScore, (p, v) => p.WegamePoints = v);

        var ordered = g.Players
            .OrderByDescending(p => p.Total)
            .ThenByDescending(p => p.Damage)                          // 总分相同：伤害高的排前
            .ThenByDescending(p => p.WegameScore ?? double.MinValue)
            .ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].Rank = i + 1;
        g.Players = ordered;
    }

    private static void AssignPoints(List<PlayerRow> players, Func<PlayerRow, double?> key, Action<PlayerRow, int> set)
    {
        foreach (var p in players) set(p, 0);
        var ranked = players.Where(p => key(p).HasValue).OrderByDescending(p => key(p)!.Value).ToList();
        double? prev = null;
        var prevPoints = 0;
        for (var i = 0; i < ranked.Count; i++)
        {
            var v = key(ranked[i])!.Value;
            var points = prev.HasValue && prev.Value == v ? prevPoints : Math.Max(TopPoints - i, 0);
            set(ranked[i], points);
            prev = v;
            prevPoints = points;
        }
    }

    /// <param name="premadeOnly">只统计和我组队过的玩家（以及我自己）。</param>
    public static List<CumulativeRow> Cumulative(IEnumerable<GameResult> games, bool premadeOnly = false)
    {
        var map = new Dictionary<string, CumulativeRow>();
        foreach (var g in games)
        foreach (var p in g.Players)
        {
            if (premadeOnly && !p.IsMe && !p.IsPremade) continue;
            var key = string.IsNullOrEmpty(p.Puuid) ? p.Name : p.Puuid;
            if (!map.TryGetValue(key, out var row)) map[key] = row = new CumulativeRow();
            row.Name = p.Name;
            row.Games++;
            row.Total += p.Total;
        }
        var list = map.Values.OrderByDescending(r => r.Total).ThenBy(r => r.Games).ToList();
        for (var i = 0; i < list.Count; i++) list[i].Rank = i + 1;
        return list;
    }
}

namespace LolRank.Core;

/// <summary>
/// 国服大区代码 → 名称。
/// 数据来自 LeagueAkari 的 src/shared/utils/platform-names.ts
/// （MIT License, Copyright (c) 2026 Hanxven, https://github.com/LeagueAkari/LeagueAkari）。
/// </summary>
public static class PlatformNames
{
    private static readonly Dictionary<string, string> Tencent = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HN10"] = "黑色玫瑰",
        ["HN1"] = "艾欧尼亚",
        ["PBE"] = "体验服",
        ["HN2"] = "祖安",
        ["HN3"] = "诺克萨斯",
        ["HN4"] = "班德尔城",
        ["HN5"] = "皮尔特洛夫",
        ["HN6"] = "战争学院",
        ["HN7"] = "巨神峰",
        ["HN8"] = "雷瑟守备",
        ["HN9"] = "裁决之地",
        ["HN11"] = "暗影岛",
        ["HN12"] = "钢铁烈阳",
        ["HN13"] = "水晶之痕",
        ["HN14"] = "均衡教派",
        ["HN15"] = "影流",
        ["HN16"] = "守望之海",
        ["HN17"] = "征服之海",
        ["HN18"] = "卡拉曼达",
        ["HN19"] = "皮城警备",
        ["WT1"] = "比尔吉沃特",
        ["WT2"] = "德玛西亚",
        ["WT3"] = "弗雷尔卓德",
        ["WT4"] = "无畏先锋",
        ["WT5"] = "恕瑞玛",
        ["WT6"] = "扭曲丛林",
        ["WT7"] = "巨龙之巢",
        ["EDU1"] = "教育网",
        ["BGP2"] = "峡谷之巅",
        ["HN14_NEW"] = "均衡教派",
        ["HN16_NEW"] = "守望之海",
        ["BGP1"] = "男爵领域",
        ["HN18_NEW"] = "卡拉曼达",
        ["HN4_NEW"] = "班德尔城",
        ["WT1_NEW"] = "比尔吉沃特",
        ["WT3_NEW"] = "弗雷尔卓德",
        ["WT2_NEW"] = "德玛西亚",
        ["WT4_NEW"] = "无畏先锋",
        ["NJ100"] = "联盟一区",
        ["GZ100"] = "联盟二区",
        ["CQ100"] = "联盟三区",
        ["TJ100"] = "联盟四区",
        ["TJ101"] = "联盟五区",
    };

    public static string Name(string platformId) =>
        string.IsNullOrEmpty(platformId) ? "" : Tencent.GetValueOrDefault(platformId, platformId);
}

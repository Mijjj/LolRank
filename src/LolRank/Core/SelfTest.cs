using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;
using LolRank.Ocr;

namespace LolRank.Core;

/// <summary>
/// LolRank.exe --selftest：不开界面，验证 LCU 连接、读取最近一局、OCR 匹配流程，结果写入 selftest.txt。
/// </summary>
public static class SelfTest
{
    public static async Task RunAsync()
    {
        var sb = new StringBuilder();
        void W(string s) { sb.AppendLine(s); Log.Info("[selftest] " + s); }
        try
        {
            var svc = new GameService();
            GameResult? game = null;
            svc.ResultUpdated += g => game = g;
            await svc.LoadLatestAsync(force: true);
            W("LCU: " + svc.LcuStatus);
            if (game == null) { W("没有读到对局"); return; }

            W($"对局 {game.GameId} 队列 {game.QueueId} 大区 {game.PlatformId} {(game.Win ? "胜" : "负")}");
            foreach (var p in game.Players)
                W($"  {p.Rank}. {p.Name} [{p.Champion}] 伤害 {p.Damage} 伤害分 {p.DamagePoints} 总分 {p.Total}");

            // 模拟一张战绩表：名字、英雄、KDA、伤害、评分
            var rnd = new Random(1);
            var expected = game.Players.ToDictionary(p => p.ChampionId, _ => Math.Round(5 + rnd.NextDouble() * 10, 1));
            using var bmp = new Bitmap(1100, 80 + 60 * game.Players.Count);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(30, 32, 40));
                using var font = new Font("Microsoft YaHei", 14);
                using var brush = new SolidBrush(Color.WhiteSmoke);
                g.DrawString("玩家            英雄          KDA          伤害        评分", font, brush, 20, 20);
                var y = 80;
                foreach (var p in game.Players)
                {
                    g.DrawString(p.Name.Split('#')[0], font, brush, 20, y);
                    g.DrawString(p.Champion, font, brush, 330, y);
                    g.DrawString($"{rnd.Next(20)}/{rnd.Next(15)}/{rnd.Next(30)}", font, brush, 520, y);
                    g.DrawString(p.Damage.ToString("N0"), font, brush, 700, y);
                    g.DrawString(expected[p.ChampionId].ToString("0.0"), font, brush, 900, y);
                    y += 60;
                }
            }
            bmp.Save(Store.PathOf("selftest-ocr.png"));
            WeGameOcr.ScoreHint = new Regex(svc.Settings.ScorePattern);
            var rows = await WeGameOcr.OcrRowsAsync(bmp);
            var m = WeGameOcr.Match(rows, game.Players, new Regex(svc.Settings.ScorePattern));
            var ok = expected.Count(kv => m.Scores.TryGetValue(kv.Key, out var v) && Math.Abs(v - kv.Value) < 0.001);
            W($"OCR 模拟测试：{ok}/{expected.Count} 个评分识别正确");
            W(m.Report);
        }
        catch (Exception ex)
        {
            W("异常: " + ex);
        }
        finally
        {
            File.WriteAllText(Store.PathOf("selftest.txt"), sb.ToString());
        }
    }
}

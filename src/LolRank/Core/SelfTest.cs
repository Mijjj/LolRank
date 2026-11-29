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

            // 模拟战绩表：普通尺寸 + 4K 全屏（150% 缩放字号）
            var rnd = new Random(1);
            var expected = game.Players.ToDictionary(p => p.ChampionId, _ => Math.Round(5 + rnd.NextDouble() * 10, 1));
            var pattern = new Regex(svc.Settings.ScorePattern);
            WeGameOcr.ScoreHint = pattern;
            foreach (var (cw, ch, fs, ox, oy, tag) in new[] { (1100, 380, 14f, 0, 0, "1100x380"), (3840, 2160, 21f, 900, 700, "4K") })
            {
                using var bmp = new Bitmap(cw, ch);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.FromArgb(30, 32, 40));
                    using var font = new Font("Microsoft YaHei", fs);
                    using var brush = new SolidBrush(Color.WhiteSmoke);
                    var k = fs / 14f;
                    float X(int v) => ox + v * k;
                    g.DrawString("WeGame  英雄联盟  战绩详情", font, brush, 20, 20);
                    g.DrawString("玩家            英雄          KDA          伤害        评分", font, brush, X(20), oy + 20 * k);
                    var y = oy + 80 * k;
                    var r2 = new Random(2);
                    foreach (var p in game.Players)
                    {
                        g.DrawString(p.Name.Split('#')[0], font, brush, X(20), y);
                        g.DrawString(p.Champion, font, brush, X(330), y);
                        g.DrawString($"{r2.Next(20)}/{r2.Next(15)}/{r2.Next(30)}", font, brush, X(520), y);
                        g.DrawString(p.Damage.ToString("N0"), font, brush, X(700), y);
                        g.DrawString(expected[p.ChampionId].ToString("0.0"), font, brush, X(900), y);
                        y += 60 * k;
                    }
                }
                bmp.Save(Store.PathOf($"selftest-ocr-{tag}.png"));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var rows = await WeGameOcr.OcrRowsAsync(bmp, game.Players);
                var m = WeGameOcr.Match(rows, game.Players, pattern);
                var ok = expected.Count(kv => m.Scores.TryGetValue(kv.Key, out var v) && Math.Abs(v - kv.Value) < 0.001);
                W($"OCR 模拟测试 {tag}：{ok}/{expected.Count} 个评分识别正确，耗时 {sw.ElapsedMilliseconds} ms");
                W(m.Report);
            }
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

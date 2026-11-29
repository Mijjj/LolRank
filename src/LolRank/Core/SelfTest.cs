using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;
using LolRank.Ocr;

namespace LolRank.Core;

/// <summary>
/// 无界面自检，结果写入 %APPDATA%\LolRank\selftest.txt：
///   LolRank.exe --selftest                       读取最近一局 + 模拟 WeGame 战绩表 OCR
///   LolRank.exe --ocrfile 图片 [x,y,w,h]          用一张真实截图（可裁剪）测试识别
/// </summary>
public static class SelfTest
{
    /// <summary>LolRank.exe --probe-cmdline：测试当前权限下能否读到 LeagueClientUx 的启动参数，结果写入 probe.txt。</summary>
    public static void ProbeCommandLine()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"管理员权限: {Lcu.LcuClient.IsElevated}");
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("LeagueClientUx"))
        {
            var nt = Lcu.LcuClient.ReadCommandLine(p.Id);
            var wmi = Lcu.LcuClient.ReadCommandLineWmi(p.Id);
            sb.AppendLine($"进程 {p.Id}: NtQueryInformationProcess {(nt == null ? "失败" : $"成功 {nt.Length} 字符, 含端口={nt.Contains("--app-port=")}")}"
                          + $"; WMI {(wmi == null ? "失败" : $"成功 {wmi.Length} 字符")}");
            p.Dispose();
        }
        File.WriteAllText(Store.PathOf("probe.txt"), sb.ToString());
    }

    public static async Task RunAsync(string[] args)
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
                W($"  {p.Name} [{p.Champion}] 伤害 {p.Damage}");
            var pattern = new Regex(svc.Settings.ScorePattern);

            var fileIdx = Array.IndexOf(args, "--ocrfile");
            if (fileIdx >= 0 && fileIdx + 1 < args.Length)
            {
                using var src = new Bitmap(args[fileIdx + 1]);
                var img = src;
                if (fileIdx + 2 < args.Length)
                {
                    var r = args[fileIdx + 2].Split(',').Select(int.Parse).ToArray();
                    img = src.Clone(new Rectangle(r[0], r[1], r[2], r[3]), src.PixelFormat);
                }
                Run(img, $"文件 {args[fileIdx + 1]} {img.Width}x{img.Height}", null);
                return;
            }

            // 模拟 WeGame 详情页：名字#tag、KDA、金钱 xx.xxk、伤害 xx.xk、评价
            var rnd = new Random(1);
            var expected = game.Players.ToDictionary(p => p.ChampionId, _ => Math.Round(5 + rnd.NextDouble() * 10, 1));
            foreach (var (cw, ch, fs, ox, oy, tag) in new[] { (1100, 420, 12f, 0, 0, "1100x420"), (3840, 2160, 21f, 900, 700, "4K") })
            {
                using var bmp = new Bitmap(cw, ch);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.FromArgb(28, 36, 40));
                    using var font = new Font("Microsoft YaHei", fs);
                    using var brush = new SolidBrush(Color.WhiteSmoke);
                    var k = fs / 12f;
                    float X(int v) => ox + v * k;
                    g.DrawString("胜方  64/56/167   KDA        金钱      英雄伤害    评价", font, brush, X(20), oy + 20 * k);
                    var y = oy + 70 * k;
                    var r2 = new Random(2);
                    foreach (var p in game.Players)
                    {
                        g.DrawString(p.Name, font, brush, X(20), y);
                        g.DrawString($"{r2.Next(20)} / {r2.Next(15)} / {r2.Next(30)}", font, brush, X(500), y + 4 * k);
                        g.DrawString($"{r2.Next(12, 25)}.{r2.Next(10, 99)}k", font, brush, X(640), y + 4 * k);
                        g.DrawString($"{p.Damage / 1000.0:0.0}k", font, brush, X(740), y + 4 * k);
                        g.DrawString(expected[p.ChampionId].ToString("0.0"), font, brush, X(850), y + 4 * k);
                        y += 55 * k;
                    }
                }
                bmp.Save(Store.PathOf($"selftest-ocr-{tag}.png"));
                Run(bmp, "模拟 " + tag, expected);
            }

            void Run(Bitmap img, string label, Dictionary<int, double>? exp)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var rows = WeGameOcr.OcrRows(img);
                var m = WeGameOcr.Match(rows, game!.Players, pattern);
                WeGameOcr.RetryMissing(img, m, pattern);
                var ok = exp == null ? "" :
                    $"，正确 {exp.Count(kv => m.Scores.TryGetValue(kv.Key, out var v) && Math.Abs(v - kv.Value) < 0.001)}/{exp.Count}";
                using var proc = System.Diagnostics.Process.GetCurrentProcess();
                W($"OCR {label}：识别到 {m.Scores.Count} 人{ok}，耗时 {sw.ElapsedMilliseconds} ms，内存 {proc.WorkingSet64 >> 20} MB（峰值 {proc.PeakWorkingSet64 >> 20} MB）");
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

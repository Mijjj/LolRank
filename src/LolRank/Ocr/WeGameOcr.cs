using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LolRank.Core;
using RapidOcrNet;
using SkiaSharp;

namespace LolRank.Ocr;

/// <summary>
/// 用 PaddleOCR（PP-OCRv5，经 RapidOcrNet / ONNX Runtime 推理）识别 WeGame 战绩详情页上的「评价」。
///
/// WeGame 详情页每个玩家一行：名字#tag、装备图标、KDA「16 / 12 / 30」、金钱「21.72k」、英雄伤害「54.8k」、评价「8.5」。
/// 做法：
/// 1. 识别出的文字块按纵坐标聚成行；
/// 2. 用队友的名字（含 #tag）或英雄名找到每个人所在的行；
/// 3. 在附近找到「数据行」（含 KDA 或 xx.xk），取它最右边的数字作为评价。
/// </summary>
public static class WeGameOcr
{
    public sealed class Token
    {
        public string Text = "";
        public RectangleF Box;
    }

    public sealed class Row
    {
        public readonly List<Token> Tokens = new();
        public float CenterY;
        public float Height;
        public string Text => string.Join(" ", Tokens.Select(t => t.Text));
        public string Compact => Normalize(string.Concat(Tokens.Select(t => t.Text)));
    }

    public sealed class MatchResult
    {
        public Dictionary<int, double> Scores = new(); // championId → 评分
        public string Report = "";
        /// <summary>找到了名字行、但没读到评价的玩家（交给 RetryMissing 补识别）。</summary>
        public List<(PlayerRow player, Row row)> Missing = new();
    }

    private const double MatchThreshold = 0.6;

    private static readonly Regex KNumber = new(@"\d[\d.,]*\s*[kK万wW]", RegexOptions.Compiled);
    private static readonly Regex Kda = new(@"\d+\s*/\s*\d+\s*/\s*\d+", RegexOptions.Compiled);
    private static readonly Regex NumericOnly = new(@"^[\d.]+$", RegexOptions.Compiled);

    // ---------------- 引擎 ----------------

    private static RapidOcr? _engine;
    private static readonly object EngineLock = new();

    private static RapidOcr Engine
    {
        get
        {
            lock (EngineLock)
            {
                if (_engine != null) return _engine;
                var dir = Path.Combine(AppContext.BaseDirectory, "models", "v5");
                var det = Path.Combine(dir, "ch_PP-OCRv5_mobile_det.onnx");
                var cls = Path.Combine(dir, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx");
                var rec = Path.Combine(dir, "ch_PP-OCRv5_rec_mobile.onnx");
                var keys = Path.Combine(dir, "ppocrv5_dict.txt");
                foreach (var f in new[] { det, cls, rec, keys })
                    if (!File.Exists(f))
                        throw new FileNotFoundException($"缺少 OCR 模型文件 {f}（models 文件夹要和 LolRank.exe 放在一起）");
                var e = new RapidOcr();
                // 关掉 ONNX Runtime 的内存池：否则识别过一次 4K 截图后会一直占着 1GB 以上内存
                var so = RapidOcr.GetDefaultSessionOptions();
                so.EnableCpuMemArena = false;
                so.EnableMemoryPattern = false;
                e.InitModels(det, cls, rec, keys, so);
                _engine = e;
                Log.Info("PaddleOCR (PP-OCRv5) 模型已加载");
                return e;
            }
        }
    }

    // ---------------- 入口 ----------------

    /// <summary>截图 → OCR → 匹配。返回匹配人数最多的一张截图的结果。</summary>
    public static Task<MatchResult> RecognizeAsync(GameResult game, Regex scorePattern, bool includeScreen) =>
        Task.Run(() => Recognize(game, scorePattern, includeScreen));

    private static MatchResult Recognize(GameResult game, Regex scorePattern, bool includeScreen)
    {
        var report = new StringBuilder();
        var shots = ScreenCapture.CaptureWeGameWindows(report);
        if (shots.Count == 0) report.AppendLine("没有找到 WeGame 窗口（见上方窗口列表）");

        MatchResult? best = null;
        Bitmap? bestImage = null;
        try
        {
            for (var si = 0; si < shots.Count + 1; si++)
            {
                // WeGame 窗口都没认出人时，手动识别再退回到整个屏幕
                if (si == shots.Count)
                {
                    if (!includeScreen || best is { Scores.Count: > 0 }) break;
                    report.AppendLine("改为截取整个屏幕");
                    shots.Add(ScreenCapture.CaptureScreen());
                }
                var shot = shots[si];
                MatchResult r;
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var rows = OcrRows(shot.Image);
                    r = Match(rows, game.Players, scorePattern);
                    if (r.Missing.Count > 0)
                    {
                        RetryMissing(shot.Image, r, scorePattern);
                        r.Missing.Clear();
                    }
                    report.AppendLine($"### {shot.Source}：匹配到 {r.Scores.Count} 人（OCR {sw.ElapsedMilliseconds} ms）");
                }
                catch (Exception ex) when (ex is not FileNotFoundException)
                {
                    report.AppendLine($"### {shot.Source}：识别出错 {ex.Message}");
                    Log.Warn($"OCR {shot.Source} 出错: {ex.Message}");
                    continue;
                }
                report.AppendLine(r.Report);
                if (best == null || r.Scores.Count > best.Scores.Count)
                {
                    best = r;
                    bestImage = shot.Image;
                }
            }

            // 留一份调试文件，方便核对识别效果
            try
            {
                (bestImage ?? shots.LastOrDefault()?.Image)?.Save(Store.PathOf("ocr-last.png"), ImageFormat.Png);
                File.WriteAllText(Store.PathOf("ocr-last.txt"), report.ToString());
            }
            catch { }
        }
        finally
        {
            foreach (var s in shots) s.Dispose();
        }

        best ??= new MatchResult();
        best.Report = report.ToString();
        return best;
    }

    // ---------------- OCR ----------------

    public static List<Row> OcrRows(Bitmap image)
    {
        // 小图放大一倍：检测器对 12px 左右的小字容易漏
        var scale = Math.Max(image.Width, image.Height) < 1800 ? 2f : 1f;
        return GroupRows(OcrTokens(image, new Rectangle(0, 0, image.Width, image.Height), scale, false));
    }

    /// <summary>识别 image 的 crop 区域（放大 scale 倍，可选灰度增强），坐标换算回原图。</summary>
    private static List<Token> OcrTokens(Bitmap image, Rectangle crop, float scale, bool enhance)
    {
        int w = Math.Max(1, (int)(crop.Width * scale)), h = Math.Max(1, (int)(crop.Height * scale));
        using var ms = new MemoryStream();
        using (var big = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(big))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                if (enhance)
                {
                    // 灰度化并拉高对比度；深色背景时反色成白底黑字（灰色小字更容易被检测到）
                    var dark = AverageLuma(image, crop) < 0.5f;
                    var k = dark ? -2.2f : 2.2f;
                    var t = dark ? 1.6f : -0.6f;
                    float r = 0.299f * k, gg = 0.587f * k, b = 0.114f * k;
                    var cm = new ColorMatrix(new[]
                    {
                        new[] { r, r, r, 0, 0 }, new[] { gg, gg, gg, 0, 0 }, new[] { b, b, b, 0, 0 },
                        new[] { 0f, 0, 0, 1, 0 }, new[] { t, t, t, 0, 1 },
                    });
                    using var ia = new ImageAttributes();
                    ia.SetColorMatrix(cm);
                    g.DrawImage(image, new Rectangle(0, 0, w, h), crop.X, crop.Y, crop.Width, crop.Height, GraphicsUnit.Pixel, ia);
                }
                else
                {
                    g.DrawImage(image, new Rectangle(0, 0, w, h), crop, GraphicsUnit.Pixel);
                }
            }
            big.Save(ms, ImageFormat.Png);
        }
        ms.Position = 0;
        using var sk = SKBitmap.Decode(ms);

        var options = RapidOcrOptions.Default with
        {
            ImgResize = Math.Min(Math.Max(sk.Width, sk.Height), 2048), // 默认 1024 会把 4K 截图缩得太小，2048 兼顾速度
            DoAngle = false,                                           // 截图里的字都是正的
        };

        OcrResult result;
        lock (EngineLock)
        {
            var engine = Engine;
            result = engine.Detect(sk, options);
        }

        var tokens = new List<Token>();
        foreach (var block in result.TextBlocks)
        {
            if (string.IsNullOrWhiteSpace(block.Text)) continue;
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            foreach (var p in block.BoxPoints)
            {
                x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y);
                x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y);
            }
            tokens.Add(new Token
            {
                Text = ToHalfWidth(block.Text.Trim()),
                Box = new RectangleF(crop.X + x0 / scale, crop.Y + y0 / scale, (x1 - x0) / scale, (y1 - y0) / scale),
            });
        }
        return tokens;
    }

    private static float AverageLuma(Bitmap image, Rectangle crop)
    {
        float sum = 0;
        var n = 0;
        for (var y = crop.Top; y < crop.Bottom; y += Math.Max(1, crop.Height / 8))
        for (var x = crop.Left; x < crop.Right; x += Math.Max(1, crop.Width / 40))
        {
            var c = image.GetPixel(x, y);
            sum += (0.299f * c.R + 0.587f * c.G + 0.114f * c.B) / 255f;
            n++;
        }
        return n == 0 ? 1 : sum / n;
    }

    /// <summary>
    /// 找到了名字但同一行没读到评价（灰色小字有时检测不到）：把名字右边那一条单独裁出来，
    /// 放大 3 倍识别，不行再做对比度增强重试。
    /// </summary>
    public static void RetryMissing(Bitmap image, MatchResult res, Regex pattern)
    {
        foreach (var (p, row) in res.Missing)
        {
            var name = Normalize(p.Name.Split('#')[0]);
            var nameTok = row.Tokens.OrderByDescending(t => Similarity(name, Normalize(t.Text))).First();
            var x0 = (int)Math.Max(0, nameTok.Box.Right + 2);
            var y0 = (int)Math.Max(0, row.CenterY - row.Height * 1.3f);
            var y1 = (int)Math.Min(image.Height, row.CenterY + row.Height * 1.3f);
            if (x0 >= image.Width - 10 || y1 - y0 < 6) continue;
            var crop = new Rectangle(x0, y0, image.Width - x0, y1 - y0);

            foreach (var (scale, enhance) in new[] { (3f, false), (3f, true), (5f, true) })
            {
                var toks = OcrTokens(image, crop, scale, enhance);
                var hit = toks.Where(t => !t.Text.Contains(',') && pattern.IsMatch(t.Text))
                    .OrderBy(t => t.Box.Left).LastOrDefault();
                if (hit != null && TryParse(pattern.Match(hit.Text).Groups[1].Value, out var v))
                {
                    res.Scores[p.ChampionId] = v;
                    res.Report += $"  ✓ 补识别 {p.Name}（{p.Champion}）→ {v}（名字右侧放大 {scale} 倍{(enhance ? "+增强" : "")}）\n";
                    break;
                }
                res.Report += $"  · 补识别 {p.Name} 放大 {scale} 倍{(enhance ? "+增强" : "")}：{string.Join(" ", toks.Select(t => t.Text))}\n";
            }
        }
    }

    /// <summary>按纵坐标把文字块聚成行，行内按横坐标排序。</summary>
    private static List<Row> GroupRows(List<Token> tokens)
    {
        var rows = new List<Row>();
        foreach (var t in tokens.OrderBy(t => t.Box.Top + t.Box.Height / 2))
        {
            var cy = t.Box.Top + t.Box.Height / 2;
            var row = rows.LastOrDefault(r => Math.Abs(r.CenterY - cy) < Math.Min(r.Height, t.Box.Height) * 0.5f);
            if (row == null)
            {
                row = new Row { CenterY = cy, Height = t.Box.Height };
                rows.Add(row);
            }
            row.Tokens.Add(t);
        }
        foreach (var r in rows)
        {
            var sorted = r.Tokens.OrderBy(t => t.Box.Left).ToList();
            r.Tokens.Clear();
            r.Tokens.AddRange(sorted);
            r.Height = sorted.Average(t => t.Box.Height);
            r.CenterY = sorted.Average(t => t.Box.Top + t.Box.Height / 2);
        }
        return rows.OrderBy(r => r.CenterY).ToList();
    }

    // ---------------- 匹配 ----------------

    public static MatchResult Match(List<Row> rows, IList<PlayerRow> players, Regex scorePattern)
    {
        var res = new MatchResult();
        var sb = new StringBuilder();

        // 每个玩家对每一行算相似度
        var cands = new List<(PlayerRow p, int row, double sim)>();
        foreach (var p in players)
            for (var i = 0; i < rows.Count; i++)
            {
                var sim = PlayerSimilarity(p, rows[i].Compact);
                if (sim >= MatchThreshold) cands.Add((p, i, sim));
            }

        // 贪心：相似度高的先占行；每人一行、一个数据行只给一个人
        var usedRows = new HashSet<int>();
        var usedStatRows = new HashSet<int>();
        var donePlayers = new HashSet<PlayerRow>();
        foreach (var (p, rowIdx, sim) in cands.OrderByDescending(c => c.sim))
        {
            if (donePlayers.Contains(p) || usedRows.Contains(rowIdx)) continue;
            var found = FindScore(rows, rowIdx, scorePattern, usedStatRows);
            if (found == null) continue;
            var (score, statRow) = found.Value;
            usedRows.Add(rowIdx);
            usedStatRows.Add(statRow);
            donePlayers.Add(p);
            res.Scores[p.ChampionId] = score;
            sb.AppendLine($"  ✓ {p.Name}（{p.Champion}）→ {score}   相似度 {sim:0.00}");
            sb.AppendLine($"      名字行: {rows[rowIdx].Text}");
            if (statRow != rowIdx) sb.AppendLine($"      数据行: {rows[statRow].Text}");
        }
        // 排除法：WeGame 结算弹窗里每个队友行都带「点赞 / 拉黑 / 一键全赞」按钮。
        // 只剩一个人没认出名字（生僻字常见），而带按钮、有评价的行也只剩一行没人认领时，这行就是他的。
        var left = players.Where(p => !donePlayers.Contains(p)).ToList();
        if (left.Count == 1)
        {
            var free = Enumerable.Range(0, rows.Count)
                .Where(i => !usedRows.Contains(i) && !usedStatRows.Contains(i)
                            && rows[i].Tokens.Any(t => t.Text.Contains("点赞") || t.Text.Contains("拉黑") || t.Text.Contains("全赞")))
                .Select(i => (i, tok: rows[i].Tokens.Where(t => !t.Text.Contains(',') && scorePattern.IsMatch(t.Text)).OrderBy(t => t.Box.Left).LastOrDefault()))
                .Where(x => x.tok != null)
                .ToList();
            if (free.Count == 1 && TryParse(scorePattern.Match(free[0].tok!.Text).Groups[1].Value, out var v))
            {
                var p = left[0];
                res.Scores[p.ChampionId] = v;
                donePlayers.Add(p);
                sb.AppendLine($"  ✓ {p.Name}（{p.Champion}）→ {v}   排除法（名字没认出来，剩下唯一一行评价）");
                sb.AppendLine($"      行: {rows[free[0].i].Text}");
            }
        }

        foreach (var p in players.Where(p => !donePlayers.Contains(p)))
        {
            var best = cands.Where(c => c.p == p).OrderByDescending(c => c.sim).ToList();
            // 优先选还没被别人占用的名字行（例如弹窗顶部也有一行自己的名字）
            var pick = best.FirstOrDefault(c => !usedRows.Contains(c.row) && !IsHeaderRow(rows[c.row]));
            if (pick.p != null) res.Missing.Add((p, rows[pick.row]));
            sb.AppendLine(best.Count == 0
                ? $"  ✗ {p.Name}（{p.Champion}）没找到名字"
                : $"  ✗ {p.Name}（{p.Champion}）找到名字但没读到评价，行: {rows[best[0].row].Text}");
        }

        sb.AppendLine("  --- 识别出的全部文字 ---");
        foreach (var r in rows) sb.AppendLine("  | " + r.Text);
        res.Report = sb.ToString();
        return res;
    }

    private static double PlayerSimilarity(PlayerRow p, string compact)
    {
        var parts = p.Name.Split('#');
        var s = Math.Max(Similarity(Normalize(parts[0]), compact), Similarity(Normalize(p.Champion), compact) * 0.95);
        // 名字被认错几个字时，#tag 的数字通常还是对的
        if (parts.Length > 1) s = Math.Max(s, Similarity(Normalize(p.Name), compact));
        return s;
    }

    /// <summary>弹窗顶部「玩家名 胜/败」那一行不是队友评价行。</summary>
    private static bool IsHeaderRow(Row r) => r.Tokens.Any(t => t.Text is "胜" or "败" or "胜利" or "失败");

    private static bool IsStatRow(Row r) => r.Tokens.Any(t => KNumber.IsMatch(t.Text) || Kda.IsMatch(t.Text));

    /// <summary>从名字行出发，找最近的数据行，取最右边的数字作为评价。</summary>
    private static (double score, int statRow)? FindScore(List<Row> rows, int idx, Regex pattern, HashSet<int> usedStatRows)
    {
        var h = rows[idx].Height;
        var lo = Math.Max(0, idx - 2);
        var hi = Math.Min(rows.Count - 1, idx + 2);
        var near = Enumerable.Range(lo, hi - lo + 1)
            .Where(i => Math.Abs(rows[i].CenterY - rows[idx].CenterY) <= h * 2.2f && !usedStatRows.Contains(i))
            .OrderBy(i => Math.Abs(rows[i].CenterY - rows[idx].CenterY))
            .ToList();

        foreach (var i in near)
        {
            if (!IsStatRow(rows[i])) continue;
            var s = ScoreInStatRow(rows, i);
            if (s != null) return (s.Value, i);
        }

        // 没有数据行特征：WeGame 结算弹窗的版式「名字 … 评价」。
        // 取名字行（以及上下错开不到一行高的文字块）里最右边的小数；带逗号的（伤害等）不算。
        var tok = rows.Where(r => Math.Abs(r.CenterY - rows[idx].CenterY) <= h * 0.8f)
            .SelectMany(r => r.Tokens)
            .Where(t => !t.Text.Contains(',') && pattern.IsMatch(t.Text))
            .OrderBy(t => t.Box.Left).LastOrDefault();
        if (tok != null && TryParse(pattern.Match(tok.Text).Groups[1].Value, out var v))
            return (v, Math.Max(0, rows.FindIndex(r => r.Tokens.Contains(tok))));
        return null;
    }

    /// <summary>数据行里「最后一个 xx.xk / KDA」之后的数字就是评价；同一行没有就看上下稍微错开的文字块。</summary>
    private static double? ScoreInStatRow(List<Row> rows, int i)
    {
        var row = rows[i];
        var anchor = -1;
        for (var k = 0; k < row.Tokens.Count; k++)
            if (KNumber.IsMatch(row.Tokens[k].Text) || Kda.IsMatch(row.Tokens[k].Text)) anchor = k;
        if (anchor < 0) return null;

        // 锚点文字块内部、锚点之后的部分（比如 “54.8k 8.5” 被识别成一块）
        var anchorText = row.Tokens[anchor].Text;
        var lastAnchor = KNumber.Matches(anchorText).Concat(Kda.Matches(anchorText))
            .OrderBy(m => m.Index + m.Length).LastOrDefault();
        var tail = new List<string>();
        if (lastAnchor != null)
        {
            var inner = anchorText[(lastAnchor.Index + lastAnchor.Length)..].Trim();
            if (inner.Length > 0) tail.Add(inner);
        }
        tail.AddRange(row.Tokens.Skip(anchor + 1).Select(t => t.Text));

        var s = ParseTail(tail);
        if (s != null) return s;

        // 评价可能和这一行上下错开一点
        var right = row.Tokens[anchor].Box.Right;
        var extra = rows.Where((r, j) => j != i && Math.Abs(r.CenterY - row.CenterY) <= row.Height * 1.2f)
            .SelectMany(r => r.Tokens).Where(t => t.Box.Left > right).OrderBy(t => t.Box.Left).Select(t => t.Text);
        return ParseTail(extra.ToList());
    }

    /// <summary>从右往左取连续的纯数字块（评价通常是一位小数，小数点可能被认丢）。</summary>
    private static double? ParseTail(List<string> tail)
    {
        var parts = new List<string>();
        for (var k = tail.Count - 1; k >= 0; k--)
        {
            var t = tail[k].Replace(" ", "").Replace('·', '.'); // 逗号是千位分隔符，不能当小数点
            if (!NumericOnly.IsMatch(t)) break;
            parts.Insert(0, t);
            if (parts.Sum(x => x.Count(char.IsDigit)) >= 3) break;
        }
        var s = string.Concat(parts).Trim('.');
        if (s.Length == 0) return null;

        var m = Regex.Match(s, @"\d{1,2}\.\d{1,2}");
        if (m.Success) return TryParse(m.Value, out var a) ? a : null;

        var digits = new string(s.Where(char.IsDigit).ToArray());
        double v = digits.Length switch
        {
            1 => digits[0] - '0',
            2 => (digits[0] - '0') + (digits[1] - '0') / 10.0,
            3 => (digits[0] - '0') * 10 + (digits[1] - '0') + (digits[2] - '0') / 10.0,
            _ => -1,
        };
        return v is > 0 and <= 30 ? v : null;
    }

    private static bool TryParse(string s, out double v) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v > 0 && v <= 30;

    // ---------------- 文本工具 ----------------

    /// <summary>全角数字/标点转半角，“12．7”“１２。７” → “12.7”。</summary>
    public static string ToHalfWidth(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c == '　') sb.Append(' ');
            else if (c == '。') sb.Append('.');
            else if (c >= '！' && c <= '～') sb.Append((char)(c - 0xFEE0));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.ToLowerInvariant())
            if (!char.IsWhiteSpace(c) && c != '#' && c != '·' && c != '.') sb.Append(c);
        return sb.ToString();
    }

    /// <summary>
    /// 名字在行文本里的近似出现程度：在长度相近的滑动窗口里取最长公共子序列 / 名字长度。
    /// 能容忍 OCR 认错一两个字。
    /// </summary>
    public static double Similarity(string name, string text)
    {
        if (name.Length < 2 || text.Length == 0) return 0;
        if (text.Contains(name, StringComparison.Ordinal)) return 1;
        var win = name.Length + 2;
        double best = 0;
        for (var start = 0; start < Math.Max(1, text.Length - name.Length + 1); start++)
        {
            var seg = text.Substring(start, Math.Min(win, text.Length - start));
            best = Math.Max(best, (double)Lcs(name, seg) / name.Length);
            if (best >= 1) break;
        }
        return best;
    }

    private static int Lcs(string a, string b)
    {
        var dp = new int[b.Length + 1];
        foreach (var ca in a)
        {
            var prev = 0;
            for (var j = 1; j <= b.Length; j++)
            {
                var tmp = dp[j];
                dp[j] = ca == b[j - 1] ? prev + 1 : Math.Max(dp[j], dp[j - 1]);
                prev = tmp;
            }
        }
        return dp[b.Length];
    }
}

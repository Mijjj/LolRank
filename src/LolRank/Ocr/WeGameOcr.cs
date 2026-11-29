using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LolRank.Core;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace LolRank.Ocr;

/// <summary>
/// 用 Windows 自带 OCR 识别 WeGame 战绩页上的评分。
/// 做法：把识别出的文字按行聚合；用 LCU 拿到的队友名字（或英雄名）定位每个人所在的行，
/// 再在这一行里找形如 “8.6” 的小数作为评分。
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
    }

    private const double MatchThreshold = 0.6;

    /// <summary>截图 → OCR → 匹配。返回匹配人数最多的一张截图的结果。</summary>
    public static async Task<MatchResult> RecognizeAsync(GameResult game, Regex scorePattern, bool includeScreen)
    {
        ScoreHint = scorePattern;
        return await RecognizeCoreAsync(game, scorePattern, includeScreen);
    }

    /// <summary>逐行重试时用来判断“这一行有没有认出评分”。</summary>
    public static Regex ScoreHint = new(@"(?<![\d.])(\d{1,2}\.\d{1,2})(?![\d.%])");

    private static async Task<MatchResult> RecognizeCoreAsync(GameResult game, Regex scorePattern, bool includeScreen)
    {
        var shots = ScreenCapture.CaptureWeGameWindows();
        if (includeScreen || shots.Count == 0) shots.Add(ScreenCapture.CaptureScreen());

        MatchResult? best = null;
        Bitmap? bestImage = null;
        var report = new StringBuilder();
        try
        {
            foreach (var shot in shots)
            {
                MatchResult r;
                try
                {
                    var rows = await OcrRowsAsync(shot.Image, game.Players);
                    r = Match(rows, game.Players, scorePattern);
                }
                catch (Exception ex)
                {
                    report.AppendLine($"### {shot.Source}：识别出错 {ex.Message}");
                    Log.Warn($"OCR {shot.Source} 出错: {ex.Message}");
                    continue;
                }
                report.AppendLine($"### {shot.Source}：匹配到 {r.Scores.Count} 人");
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
                bestImage?.Save(Store.PathOf("ocr-last.png"), ImageFormat.Png);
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

    private static OcrEngine CreateEngine() =>
        OcrEngine.TryCreateFromLanguage(new Language("zh-Hans-CN"))
        ?? OcrEngine.TryCreateFromUserProfileLanguages()
        ?? throw new InvalidOperationException("系统没有中文 OCR 语言包（设置 → 时间和语言 → 语言 → 中文 → 可选功能 → 光学字符识别）");

    /// <param name="players">只对可能是这些玩家的行做逐行补识别（为空则全部行），大截图时省很多时间。</param>
    public static async Task<List<Row>> OcrRowsAsync(Bitmap image, IList<PlayerRow>? players = null)
    {
        var engine = CreateEngine();
        var rows = GroupRows(await OcrWordsAsync(engine, image, new Rectangle(0, 0, image.Width, image.Height), 2.0));

        // 整图识别时，离得远的列（比如最右边的评分）经常被漏掉。
        // 对每一行再单独裁一条横条识别一次，取识别出字更多的结果。
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (players != null && !players.Any(p => PlayerSimilarity(p, r.Compact) >= MatchThreshold)) continue;
            var top = (int)Math.Max(0, r.CenterY - r.Height * 1.1f);
            var bottom = (int)Math.Min(image.Height, r.CenterY + r.Height * 1.1f);
            if (bottom - top < 6) continue;
            var crop = new Rectangle(0, top, image.Width, bottom - top);
            // 依次尝试：原图放大 3 倍 → 灰度反色增强 → 放大 4 倍；某次认出评分就停
            foreach (var (enhance, scale) in new[] { (false, 3.0), (true, 3.0), (true, 4.0), (false, 1.5) })
            {
                var band = GroupRows(await OcrWordsAsync(engine, image, crop, scale, enhance));
                var best = band.OrderBy(b => Math.Abs(b.CenterY - r.CenterY)).FirstOrDefault();
                if (best == null) continue;
                var bestHas = HasScore(best);
                if (bestHas && !HasScore(rows[i]) || !HasScore(rows[i]) && CharCount(best) > CharCount(rows[i]))
                    rows[i] = best;
                if (HasScore(rows[i])) break;
            }
            if (!HasScore(rows[i])) await RecoverIsolatedAsync(engine, image, crop, rows[i]);
        }
        return rows;
    }

    /// <summary>
    /// 兜底：按像素找出这一行里没被识别到的文字块（比如孤立在右边的短数字），逐块单独识别。
    /// </summary>
    private static async Task RecoverIsolatedAsync(OcrEngine zhEngine, Bitmap image, Rectangle band, Row row)
    {
        // 中文引擎对孤立的纯数字几乎不出结果，补漏优先用英文引擎
        var engines = new List<OcrEngine>();
        if (OcrEngine.TryCreateFromLanguage(new Language("en-US")) is { } en) engines.Add(en);
        engines.Add(zhEngine);
        var bg = image.GetPixel(Math.Max(0, band.Right - 2), band.Top + band.Height / 2);
        float Luma(Color c) => (0.299f * c.R + 0.587f * c.G + 0.114f * c.B) / 255f;
        var bgL = Luma(bg);

        var ink = new bool[band.Width];
        for (var x = 0; x < band.Width; x++)
        for (var y = band.Top; y < band.Bottom; y += 2)
            if (Math.Abs(Luma(image.GetPixel(band.Left + x, y)) - bgL) > 0.25f) { ink[x] = true; break; }

        var gap = (int)Math.Max(8, row.Height * 1.5f);
        var segments = new List<(int start, int end)>();
        int? segStart = null;
        var lastInk = -1;
        for (var x = 0; x < band.Width; x++)
        {
            if (!ink[x]) continue;
            if (segStart == null) segStart = x;
            else if (x - lastInk > gap) { segments.Add((segStart.Value, lastInk)); segStart = x; }
            lastInk = x;
        }
        if (segStart != null) segments.Add((segStart.Value, lastInk));

        var pad = (int)Math.Max(4, row.Height * 0.6f);
        var added = false;
        foreach (var (s0, s1) in segments)
        {
            float left = band.Left + s0, right = band.Left + s1;
            if (row.Tokens.Any(t => t.Box.Right > left - 2 && t.Box.Left < right + 2)) continue; // 已识别
            var x0 = Math.Max(0, (int)left - pad);
            var x1 = Math.Min(image.Width, (int)right + pad);
            var crop = new Rectangle(x0, band.Top, x1 - x0, band.Height);
            var found = false;
            foreach (var engine in engines)
            foreach (var (enhance, scale) in new[] { (true, 4.0), (false, 4.0), (true, 2.0) })
            {
                if (found) break;
                var words = await OcrWordsAsync(engine, image, crop, scale, enhance, margin: (int)(row.Height * 3));
                Log.Debug($"OCR 补漏 [{crop}] enhance={enhance} x{scale}: {string.Join(" ", words.Select(w => w.Text))}");
                if (words.Count == 0) continue;
                var text = string.Concat(words.OrderBy(w => w.Box.Left).Select(w => w.Text));
                if (!ScoreHint.IsMatch(text)) continue;
                row.Tokens.Add(new Token { Text = text, Box = words.Select(w => w.Box).Aggregate(RectangleF.Union) });
                found = added = true;
            }
        }
        if (added)
        {
            var sorted = row.Tokens.OrderBy(t => t.Box.Left).ToList();
            row.Tokens.Clear();
            row.Tokens.AddRange(sorted);
        }
    }

    private static int CharCount(Row r) => r.Tokens.Sum(t => t.Text.Length);

    private static bool HasScore(Row r) => r.Tokens.Any(t => ScoreHint.IsMatch(t.Text));

    /// <summary>识别 image 中 crop 区域，坐标换算回原图。</summary>
    private static async Task<List<Token>> OcrWordsAsync(OcrEngine engine, Bitmap image, Rectangle crop, double maxScale,
        bool enhance = false, int margin = 0)
    {
        // 引擎对图片边长有上限（常见为 2600px）。放大后放不下就切成有重叠的小块分别识别，
        // 而不是整体缩小（4K 截图整体缩小后小字基本认不出来）。
        var limit = OcrEngine.MaxImageDimension - 2;
        var scale = maxScale;
        var tile = (int)(limit / scale) - 2 * margin;
        if (tile < 200)
        {
            // 放大倍数太大，连一块都放不下：降低倍数
            scale = Math.Max(0.5, limit / (double)(200 + 2 * margin));
            tile = (int)(limit / scale) - 2 * margin;
        }
        if (crop.Width <= tile && crop.Height <= tile)
            return await OcrSingleAsync(engine, image, crop, scale, enhance, margin);

        var overlap = Math.Min(tile / 5, 300);
        var step = tile - overlap;
        var all = new List<Token>();
        for (var y = crop.Top; ; y += step)
        {
            var hgt = Math.Min(tile, crop.Bottom - y);
            for (var x = crop.Left; ; x += step)
            {
                var wid = Math.Min(tile, crop.Right - x);
                foreach (var t in await OcrSingleAsync(engine, image, new Rectangle(x, y, wid, hgt), scale, enhance, margin))
                {
                    // 重叠区里同一个词会被认两次（其中一次可能被切断）：保留面积大的那个
                    var dup = all.FindIndex(o => IoU(o.Box, t.Box) > 0.3f);
                    if (dup < 0) all.Add(t);
                    else if (Area(t.Box) > Area(all[dup].Box)) all[dup] = t;
                }
                if (x + wid >= crop.Right) break;
            }
            if (y + hgt >= crop.Bottom) break;
        }
        return all;
    }

    private static float Area(RectangleF r) => r.Width * r.Height;

    private static float IoU(RectangleF a, RectangleF b)
    {
        var i = RectangleF.Intersect(a, b);
        if (i.IsEmpty) return 0;
        var inter = Area(i);
        return inter / Math.Min(Area(a), Area(b));
    }

    private static async Task<List<Token>> OcrSingleAsync(OcrEngine engine, Bitmap image, Rectangle crop, double scale,
        bool enhance, int margin)
    {
        // 放大小字能明显提高识别率，但不能超过引擎的最大尺寸
        int w = Math.Max(1, (int)(crop.Width * scale)), h = Math.Max(1, (int)(crop.Height * scale));
        // margin：四周补一圈背景色，小块文字单独识别时引擎需要留白
        var m = (int)(margin * scale);
        using var scaled = new Bitmap(w + 2 * m, h + 2 * m, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.TranslateTransform(m, m);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            if (enhance)
            {
                // 灰度化；深色背景时反色成白底黑字，并拉高对比度
                var dark = AverageLuma(image, crop) < 0.5f;
                var k = dark ? -1.6f : 1.6f;
                var t = dark ? 1.3f : -0.3f;
                float r = 0.299f * k, gg = 0.587f * k, b = 0.114f * k;
                var cm = new ColorMatrix(new[]
                {
                    new[] { r, r, r, 0, 0 },
                    new[] { gg, gg, gg, 0, 0 },
                    new[] { b, b, b, 0, 0 },
                    new[] { 0f, 0, 0, 1, 0 },
                    new[] { t, t, t, 0, 1 },
                });
                using var ia = new ImageAttributes();
                ia.SetColorMatrix(cm);
                g.DrawImage(image, new Rectangle(0, 0, w, h), crop.X, crop.Y, crop.Width, crop.Height, GraphicsUnit.Pixel, ia);
            }
            else
            {
                g.DrawImage(image, new Rectangle(0, 0, w, h), crop, GraphicsUnit.Pixel);
            }
            if (m > 0)
            {
                // 边距填成（处理后的）背景色
                g.ResetTransform();
                using var bgBrush = new SolidBrush(scaled.GetPixel(m + 1, m + 1));
                g.FillRectangle(bgBrush, 0, 0, w + 2 * m, m);
                g.FillRectangle(bgBrush, 0, h + m, w + 2 * m, m);
                g.FillRectangle(bgBrush, 0, m, m, h);
                g.FillRectangle(bgBrush, w + m, m, m, h);
            }
        }

        if (margin > 0 && Environment.GetEnvironmentVariable("LOLRANK_OCR_DEBUG") == "1")
            scaled.Save(Store.PathOf($"ocr-debug-{crop.X}-{crop.Y}-{enhance}-{scale:0.#}.png"), ImageFormat.Png);
        using var ms = new MemoryStream();
        scaled.Save(ms, ImageFormat.Png);
        ms.Position = 0;
        var decoder = await BitmapDecoder.CreateAsync(ms.AsRandomAccessStream());
        using var soft = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var result = await engine.RecognizeAsync(soft);

        var words = new List<Token>();
        foreach (var line in result.Lines)
        foreach (var word in line.Words)
        {
            var b = word.BoundingRect;
            words.Add(new Token
            {
                Text = ToHalfWidth(word.Text),
                Box = new RectangleF((float)(crop.X + (b.X - m) / scale), (float)(crop.Y + (b.Y - m) / scale),
                    (float)(b.Width / scale), (float)(b.Height / scale)),
            });
        }
        return words;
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

    /// <summary>全角数字/标点转半角，“12．7”“１２。７” → “12.7”。</summary>
    public static string ToHalfWidth(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c == '\u3000') sb.Append(' ');
            else if (c == '。') sb.Append('.');
            else if (c >= '\uFF01' && c <= '\uFF5E') sb.Append((char)(c - 0xFEE0));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>按纵坐标把单词聚成行，行内相邻且间距小的单词合并成一个 token。</summary>
    private static List<Row> GroupRows(List<Token> words)
    {
        var rows = new List<Row>();
        var raw = new List<List<Token>>();
        foreach (var w in words.OrderBy(w => w.Box.Top + w.Box.Height / 2))
        {
            var cy = w.Box.Top + w.Box.Height / 2;
            var idx = rows.FindLastIndex(r => Math.Abs(r.CenterY - cy) < Math.Max(r.Height, w.Box.Height) * 0.5f);
            if (idx < 0)
            {
                rows.Add(new Row { CenterY = cy, Height = w.Box.Height });
                raw.Add(new List<Token>());
                idx = rows.Count - 1;
            }
            raw[idx].Add(w);
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var ws = raw[i].OrderBy(w => w.Box.Left).ToList();
            rows[i].Height = ws.Average(w => w.Box.Height);
            Token? cur = null;
            foreach (var w in ws)
            {
                if (cur != null && w.Box.Left - cur.Box.Right < rows[i].Height * 0.35f)
                {
                    cur.Text += w.Text;
                    cur.Box = RectangleF.Union(cur.Box, w.Box);
                }
                else
                {
                    cur = new Token { Text = w.Text, Box = w.Box };
                    rows[i].Tokens.Add(cur);
                }
            }
        }
        return rows;
    }

    // ---------------- 匹配 ----------------

    public static MatchResult Match(List<Row> rows, IList<PlayerRow> players, Regex scorePattern)
    {
        var res = new MatchResult();
        var sb = new StringBuilder();

        // 每个玩家对每一行算相似度（名字或英雄名，取较大者）
        var cands = new List<(PlayerRow p, int row, double sim)>();
        foreach (var p in players)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                var compact = rows[i].Compact;
                var sim = PlayerSimilarity(p, compact);
                if (sim >= MatchThreshold) cands.Add((p, i, sim));
            }
        }

        // 贪心：相似度高的先占行，一行只给一个人
        var usedRows = new HashSet<int>();
        var donePlayers = new HashSet<PlayerRow>();
        foreach (var (p, rowIdx, sim) in cands.OrderByDescending(c => c.sim))
        {
            if (donePlayers.Contains(p) || usedRows.Contains(rowIdx)) continue;
            var score = FindScore(rows, rowIdx, scorePattern);
            if (score == null) continue;
            usedRows.Add(rowIdx);
            donePlayers.Add(p);
            res.Scores[p.ChampionId] = score.Value;
            sb.AppendLine($"  ✓ {p.Name}（{p.Champion}）→ {score.Value}   相似度 {sim:0.00}   行: {rows[rowIdx].Text}");
        }
        foreach (var p in players.Where(p => !donePlayers.Contains(p)))
            sb.AppendLine($"  ✗ {p.Name}（{p.Champion}）没匹配到");

        sb.AppendLine("  --- 识别出的全部文字 ---");
        foreach (var r in rows) sb.AppendLine("  | " + r.Text);
        res.Report = sb.ToString();
        return res;
    }

    private static double PlayerSimilarity(PlayerRow p, string compact) =>
        Math.Max(Similarity(Normalize(p.Name.Split('#')[0]), compact), Similarity(Normalize(p.Champion), compact) * 0.95);

    /// <summary>在该行（找不到再看上下相邻行）里找评分。</summary>
    private static double? FindScore(List<Row> rows, int idx, Regex pattern)
    {
        foreach (var i in new[] { idx, idx + 1, idx - 1 })
        {
            if (i < 0 || i >= rows.Count) continue;
            if (i != idx && Math.Abs(rows[i].CenterY - rows[idx].CenterY) > rows[idx].Height * 2.5f) continue;
            foreach (var t in rows[i].Tokens)
            {
                var m = pattern.Match(t.Text);
                if (m.Success && double.TryParse(m.Groups[m.Groups.Count > 1 ? 1 : 0].Value,
                        NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    return v;
            }
        }
        return null;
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

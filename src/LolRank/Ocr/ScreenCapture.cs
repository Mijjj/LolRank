using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace LolRank.Ocr;

/// <summary>截取 WeGame 的窗口（被遮挡也能截）；或截整个屏幕（会把 LolRank 自己的窗口涂黑）。</summary>
public static class ScreenCapture
{
    public sealed record Shot(string Source, Bitmap Image) : IDisposable
    {
        public void Dispose() => Image.Dispose();
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private const uint PwRenderFullContent = 2;

    private sealed record Win(IntPtr Handle, uint Pid, string Process, string Title, Rectangle Bounds);

    private static List<Win> TopWindows()
    {
        var names = new Dictionary<uint, string>();
        foreach (var p in Process.GetProcesses())
        {
            try { names[(uint)p.Id] = p.ProcessName; }
            catch { }
            finally { p.Dispose(); }
        }

        var list = new List<Win>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            if (!GetWindowRect(h, out var r)) return true;
            GetWindowThreadProcessId(h, out var pid);
            var title = new StringBuilder(256);
            GetWindowText(h, title, title.Capacity);
            list.Add(new Win(h, pid, names.GetValueOrDefault(pid, "?"), title.ToString(),
                Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static bool IsWeGame(Win w)
    {
        if (w.Pid == (uint)Environment.ProcessId) return false;
        var n = w.Process.ToLowerInvariant();
        // pallas：WeGame 的游戏助手进程，对局结束后右下角弹出的「队友 / 评价」窗口就是它
        return n.StartsWith("wegame") || n.StartsWith("tgp") || n.Contains("lolhelper") || n == "pallas"
               || w.Title.Contains("WeGame", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>WeGame 所有可见、未最小化、足够大的顶层窗口。找不到时把所有窗口写进 report 方便排查。</summary>
    public static List<Shot> CaptureWeGameWindows(StringBuilder report)
    {
        var all = TopWindows();
        var shots = new List<Shot>();
        foreach (var w in all.Where(IsWeGame))
        {
            if (w.Bounds.Width < 300 || w.Bounds.Height < 300) continue;
            var bmp = new Bitmap(w.Bounds.Width, w.Bounds.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                var hdc = g.GetHdc();
                try { PrintWindow(w.Handle, hdc, PwRenderFullContent); }
                finally { g.ReleaseHdc(hdc); }
            }

            // 部分窗口 PrintWindow 拿到的是黑图，退回到从屏幕上复制（要求窗口在前台可见）
            var how = "PrintWindow";
            if (IsBlank(bmp))
            {
                using var g = Graphics.FromImage(bmp);
                g.CopyFromScreen(w.Bounds.Left, w.Bounds.Top, 0, 0, w.Bounds.Size);
                MaskOwnWindows(g, w.Bounds.Location);
                how = "屏幕复制";
            }
            shots.Add(new Shot($"WeGame 窗口「{w.Title}」({w.Process}) {w.Bounds.Width}x{w.Bounds.Height} {how}", bmp));
        }

        if (shots.Count == 0)
        {
            report.AppendLine("可见窗口列表（进程 / 标题 / 大小）：");
            foreach (var w in all.Where(w => w.Bounds.Width >= 300 && w.Bounds.Height >= 200))
                report.AppendLine($"  {w.Process} / 「{w.Title}」 / {w.Bounds}");
        }
        return shots;
    }

    /// <summary>WeGame 结算弹窗（pallas 进程）的位置，物理像素；没有则返回 null。</summary>
    public static Rectangle? FindWeGamePopup() =>
        TopWindows().Where(w => w.Process.Equals("pallas", StringComparison.OrdinalIgnoreCase)
                                && w.Bounds.Width >= 300 && w.Bounds.Height >= 300)
            .Select(w => (Rectangle?)w.Bounds).FirstOrDefault();

    public static Shot CaptureScreen()
    {
        var b = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        var bmp = new Bitmap(b.Width, b.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(b.Left, b.Top, 0, 0, b.Size);
            MaskOwnWindows(g, b.Location);
        }
        return new Shot($"整个屏幕 {b.Width}x{b.Height}（已遮住 LolRank 和 LoL 客户端）", bmp);
    }

    /// <summary>
    /// 把 LolRank 自己的窗口和 LoL 客户端涂黑：前者有我们自己的表格，后者的记分板（伤害、战损比）
    /// 都会被误当成 WeGame 评价。
    /// </summary>
    private static void MaskOwnWindows(Graphics g, Point origin)
    {
        foreach (var w in TopWindows().Where(w => w.Pid == (uint)Environment.ProcessId
                                                  || w.Process.StartsWith("LeagueClient", StringComparison.OrdinalIgnoreCase)))
        {
            var r = w.Bounds;
            r.Offset(-origin.X, -origin.Y);
            g.FillRectangle(Brushes.Black, r);
        }
    }

    private static bool IsBlank(Bitmap bmp)
    {
        var first = bmp.GetPixel(bmp.Width / 2, bmp.Height / 2);
        for (var i = 1; i < 10; i++)
        {
            var px = bmp.GetPixel(bmp.Width * i / 10, bmp.Height * ((i * 7) % 10 + 1) / 12);
            if (px != first) return false;
        }
        return true;
    }
}

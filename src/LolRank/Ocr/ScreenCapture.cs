using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace LolRank.Ocr;

/// <summary>截取 WeGame 的窗口（包括被遮挡的窗口），失败时可截整个屏幕。</summary>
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

    private static bool IsWeGameProcess(string name)
    {
        var n = name.ToLowerInvariant();
        return n.StartsWith("wegame") || n.StartsWith("tgp") || n.Contains("lolhelper");
    }

    /// <summary>WeGame 所有可见、未最小化、足够大的顶层窗口。</summary>
    public static List<Shot> CaptureWeGameWindows()
    {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcesses())
        {
            try { if (IsWeGameProcess(p.ProcessName)) pids.Add((uint)p.Id); }
            catch { }
            finally { p.Dispose(); }
        }

        var shots = new List<Shot>();
        if (pids.Count == 0) return shots;

        var handles = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pids.Contains(pid) && IsWindowVisible(h) && !IsIconic(h)) handles.Add(h);
            return true;
        }, IntPtr.Zero);

        foreach (var h in handles)
        {
            if (!GetWindowRect(h, out var r)) continue;
            int w = r.Right - r.Left, ht = r.Bottom - r.Top;
            if (w < 500 || ht < 300) continue;

            var title = new StringBuilder(256);
            GetWindowText(h, title, title.Capacity);
            var bmp = new Bitmap(w, ht, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                var hdc = g.GetHdc();
                try { PrintWindow(h, hdc, PwRenderFullContent); }
                finally { g.ReleaseHdc(hdc); }
            }

            // 部分窗口 PrintWindow 拿到的是黑图，退回到从屏幕上复制（要求窗口在前台可见）
            if (IsBlank(bmp))
            {
                using var g = Graphics.FromImage(bmp);
                g.CopyFromScreen(r.Left, r.Top, 0, 0, new Size(w, ht));
            }
            shots.Add(new Shot($"WeGame 窗口「{title}」{w}x{ht}", bmp));
        }
        return shots;
    }

    public static Shot CaptureScreen()
    {
        var b = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        var bmp = new Bitmap(b.Width, b.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(b.Left, b.Top, 0, 0, b.Size);
        return new Shot($"整个屏幕 {b.Width}x{b.Height}", bmp);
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

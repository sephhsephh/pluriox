using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Pluriox;

/// <summary>
/// One look at a Roblox client's window: the picture, plus the text read from it two ways (smooth and
/// pixel-perfect scaling, because pixel-art game fonts read better one way or the other).
/// Positions are in screen pixels, ready to click.
/// </summary>
public sealed class GameSnapshot : IDisposable
{
    private readonly byte[] _px;
    private readonly int _stride;
    public Bitmap Bitmap { get; }
    public Point Origin { get; }
    public List<ScreenLine> Lines { get; }
    public int Width => Bitmap.Width;
    public int Height => Bitmap.Height;

    private GameSnapshot(Bitmap bmp, Point origin, List<ScreenLine> lines)
    {
        Bitmap = bmp;
        Origin = origin;
        Lines = lines;
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            _stride = data.Stride;
            _px = new byte[_stride * bmp.Height];
            Marshal.Copy(data.Scan0, _px, 0, _px.Length);
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>Captures and reads a window. Null if it can't be captured (minimized, closed).</summary>
    public static async Task<GameSnapshot?> TakeAsync(IntPtr hwnd)
    {
        var bmp = ScreenText.CaptureClient(hwnd, out var origin);
        if (bmp == null) return null;
        return await FromBitmapAsync(bmp, origin);
    }

    public static async Task<GameSnapshot> FromBitmapAsync(Bitmap bmp, Point origin)
    {
        var smooth = await ScreenText.ReadAsync(bmp, origin, pixelFont: false);
        var crisp = await ScreenText.ReadAsync(bmp, origin, pixelFont: true);
        // Small (tiled) windows: one more, bigger pixel-perfect pass so tiny pixel text is readable.
        var big = bmp.Width < 850 ? await ScreenText.ReadAsync(bmp, origin, pixelFont: true, minWidth: 2400) : [];
        return new GameSnapshot(bmp, origin, [.. smooth, .. crisp, .. big]);
    }

    /// <summary>Position as a fraction of the window (0..1), for "bottom-right corner" style checks.</summary>
    public (double X, double Y) Relative(Point screen) =>
        ((screen.X - Origin.X) / (double)Width, (screen.Y - Origin.Y) / (double)Height);

    /// <summary>
    /// A line of text that reads like <paramref name="target"/> (letters only, case ignored, a few
    /// misread letters allowed), optionally only where <paramref name="where"/> says (relative 0..1).
    /// </summary>
    public ScreenLine? FindText(string target, Func<double, double, bool>? where = null, bool exactWords = false)
    {
        string want = Letters(target);
        ScreenLine? best = null;
        int bestScore = int.MaxValue;
        foreach (var line in Lines)
        {
            var (rx, ry) = Relative(line.Center);
            if (where != null && !where(rx, ry)) continue;
            string got = Letters(line.Text);
            if (got.Length == 0) continue;
            int score = got.Contains(want) && !exactWords ? 0 : Distance(got, want);
            int allowed = Math.Max(1, want.Length / 3);
            if (score <= allowed && score < bestScore) { best = line; bestScore = score; }
        }
        return best;
    }

    /// <summary>
    /// Solid areas of one color (buttons), as screen rectangles, biggest first. <paramref name="match"/>
    /// gets (r, g, b). <paramref name="area"/> limits the search to part of the window (screen pixels).
    /// </summary>
    public List<Rectangle> Blobs(Func<int, int, int, bool> match, Rectangle? area = null, int minWidth = 30, int minHeight = 10,
        double minAspect = 0, double minFill = 0.6)
    {
        const int step = 2;
        var limit = new Rectangle(0, 0, Width, Height);
        if (area is { } a)
            limit = Rectangle.Intersect(limit, new Rectangle(a.X - Origin.X, a.Y - Origin.Y, a.Width, a.Height));
        if (limit.Width <= 0 || limit.Height <= 0) return [];

        int gw = limit.Width / step, gh = limit.Height / step;
        var on = new bool[gw * gh];
        for (int gy = 0; gy < gh; gy++)
        for (int gx = 0; gx < gw; gx++)
        {
            int x = limit.X + gx * step, y = limit.Y + gy * step;
            int i = y * _stride + x * 4;
            on[gy * gw + gx] = match(_px[i + 2], _px[i + 1], _px[i]);
        }

        var found = new List<Rectangle>();
        var seen = new bool[on.Length];
        var queue = new Queue<int>();
        for (int s = 0; s < on.Length; s++)
        {
            if (!on[s] || seen[s]) continue;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = 0, maxY = 0, count = 0;
            seen[s] = true;
            queue.Enqueue(s);
            while (queue.Count > 0)
            {
                int c = queue.Dequeue(), cx = c % gw, cy = c / gw;
                count++;
                if (cx < minX) minX = cx; if (cx > maxX) maxX = cx;
                if (cy < minY) minY = cy; if (cy > maxY) maxY = cy;
                if (cx > 0 && on[c - 1] && !seen[c - 1]) { seen[c - 1] = true; queue.Enqueue(c - 1); }
                if (cx < gw - 1 && on[c + 1] && !seen[c + 1]) { seen[c + 1] = true; queue.Enqueue(c + 1); }
                if (cy > 0 && on[c - gw] && !seen[c - gw]) { seen[c - gw] = true; queue.Enqueue(c - gw); }
                if (cy < gh - 1 && on[c + gw] && !seen[c + gw]) { seen[c + gw] = true; queue.Enqueue(c + gw); }
            }
            int w = (maxX - minX + 1) * step, h = (maxY - minY + 1) * step;
            double fill = count / (double)((maxX - minX + 1) * (maxY - minY + 1));
            if (w < minWidth || h < minHeight || w / (double)h < minAspect || fill < minFill) continue;
            found.Add(new Rectangle(Origin.X + limit.X + minX * step, Origin.Y + limit.Y + minY * step, w, h));
        }
        return found.OrderByDescending(r => r.Width * r.Height).ToList();
    }

    /// <summary>Does this one line read like <paramref name="target"/> (whole line, a misread letter allowed)?</summary>
    public bool FindTextIn(ScreenLine line, string target)
    {
        string want = Letters(target), got = Letters(line.Text);
        return got.Length > 0 && Distance(got, want) <= Math.Max(1, want.Length / 4);
    }

    /// <summary>Share of pixels inside a screen rectangle that match (r, g, b).</summary>
    public double Fraction(Rectangle screen, Func<int, int, int, bool> match)
    {
        var r = Rectangle.Intersect(new Rectangle(0, 0, Width, Height),
            new Rectangle(screen.X - Origin.X, screen.Y - Origin.Y, screen.Width, screen.Height));
        int hit = 0, total = 0;
        for (int y = r.Top; y < r.Bottom; y += 2)
        for (int x = r.Left; x < r.Right; x += 2)
        {
            int i = y * _stride + x * 4;
            total++;
            if (match(_px[i + 2], _px[i + 1], _px[i])) hit++;
        }
        return total == 0 ? 0 : hit / (double)total;
    }

    public static Point Center(Rectangle r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);

    private static string Letters(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
        for (int j = 1; j <= b.Length; j++)
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    public void Dispose() => Bitmap.Dispose();
}

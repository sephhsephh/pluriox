using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Pluriox;

/// <summary>
/// Finds the big blue Play button on a Roblox game page in a captured browser window. The button only
/// has a ▶ icon (no text or label Windows can read), so it's found by its color and shape:
/// a solid rgb(51, 95, 255) bar, much wider than tall.
/// </summary>
public static class BrowserPlay
{
    private const int Step = 2; // sample every other pixel: plenty for a 300x60 button, and fast

    /// <summary>Center of the Play button in bitmap pixels, or null if there isn't one.</summary>
    public static Point? FindPlayButton(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] px;
        int stride = data.Stride;
        try
        {
            px = new byte[stride * h];
            Marshal.Copy(data.Scan0, px, 0, px.Length);
        }
        finally { bmp.UnlockBits(data); }

        int gw = w / Step, gh = h / Step;
        var blue = new bool[gw * gh];
        for (int gy = 0; gy < gh; gy++)
        for (int gx = 0; gx < gw; gx++)
        {
            int i = gy * Step * stride + gx * Step * 4; // BGRA
            int b = px[i], g = px[i + 1], r = px[i + 2];
            // Roblox's "action" blue, allowing for hover shading and image compression.
            blue[gy * gw + gx] = Math.Abs(r - 51) <= 32 && Math.Abs(g - 95) <= 34 && b >= 215;
        }

        var seen = new bool[blue.Length];
        var queue = new Queue<int>();
        (Rectangle Box, int Count)? best = null;
        for (int start = 0; start < blue.Length; start++)
        {
            if (!blue[start] || seen[start]) continue;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = 0, maxY = 0, count = 0;
            seen[start] = true;
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                int cx = c % gw, cy = c / gw;
                count++;
                minX = Math.Min(minX, cx); maxX = Math.Max(maxX, cx);
                minY = Math.Min(minY, cy); maxY = Math.Max(maxY, cy);
                if (cx > 0) Visit(c - 1);
                if (cx < gw - 1) Visit(c + 1);
                if (cy > 0) Visit(c - gw);
                if (cy < gh - 1) Visit(c + gw);
            }

            var box = new Rectangle(minX * Step, minY * Step, (maxX - minX + 1) * Step, (maxY - minY + 1) * Step);
            double fill = count / (double)((maxX - minX + 1) * (maxY - minY + 1));
            double aspect = box.Width / (double)Math.Max(1, box.Height);
            // A wide, solid bar (the white ▶ in the middle takes a little of the fill).
            bool looksLikePlay = box.Width >= 110 && box.Height >= 26 && box.Height <= 140
                                 && aspect is >= 2.5 and <= 10 && fill >= 0.72
                                 && HasPlayTriangle(px, stride, box);
            if (looksLikePlay && (best == null || box.Width * box.Height > best.Value.Box.Width * best.Value.Box.Height))
                best = (box, count);
        }
        return best is { } hit ? new Point(hit.Box.X + hit.Box.Width / 2, hit.Box.Y + hit.Box.Height / 2) : null;

        void Visit(int n)
        {
            if (blue[n] && !seen[n]) { seen[n] = true; queue.Enqueue(n); }
        }
    }

    /// <summary>
    /// The real Play button has a solid white ▶ in its middle: plenty of white, more of it on the left
    /// than the right. The "Roblox is now loading" popup has a blue bar with a thin, round spinner
    /// instead; pressing that could start a second client, so it must not match.
    /// </summary>
    private static bool HasPlayTriangle(byte[] px, int stride, Rectangle box)
    {
        int side = (int)(box.Height * 0.7);
        int cx = box.X + box.Width / 2, cy = box.Y + box.Height / 2;
        int left = 0, right = 0, total = 0;
        for (int y = cy - side / 2; y < cy + side / 2; y++)
        for (int x = cx - side / 2; x < cx + side / 2; x++)
        {
            int i = y * stride + x * 4;
            if (i < 0 || i + 2 >= px.Length) continue;
            total++;
            int lo = Math.Min(px[i], Math.Min(px[i + 1], px[i + 2])), hi = Math.Max(px[i], Math.Max(px[i + 1], px[i + 2]));
            if (lo > 200 && hi - lo < 35) // white or near-white (not the blue around it)
            {
                if (x < cx) left++; else right++;
            }
        }
        if (total == 0) return false;
        double white = (left + right) / (double)total;
        return white >= 0.12 && left > right * 1.25;
    }
}

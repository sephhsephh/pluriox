using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;

namespace Pluriox;

/// <summary>One line of text read from a window, with its position in screen pixels.</summary>
public sealed record ScreenLine(string Text, RectangleF Bounds)
{
    public System.Drawing.Point Center => new((int)(Bounds.X + Bounds.Width / 2), (int)(Bounds.Y + Bounds.Height / 2));
}

/// <summary>
/// Reads the text a Roblox client is showing, using Windows' own built-in text recognition (OCR).
/// Roblox draws its menus itself, so there are no real buttons to find; reading the pixels is the only
/// way to tell where its "Reconnect" button is. Nothing is sent anywhere: it all runs on this PC.
/// </summary>
public static class ScreenText
{
    private static OcrEngine? _engine;
    /// <summary>Windows' text reader handles one picture at a time; every read waits its turn here.</summary>
    private static readonly SemaphoreSlim OcrTurn = new(1, 1);
    private static bool _tried;

    private static OcrEngine? Engine
    {
        get
        {
            if (_tried) return _engine;
            _tried = true;
            try
            {
                _engine = OcrEngine.TryCreateFromUserProfileLanguages()
                          ?? OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"));
            }
            catch (Exception) { _engine = null; }
            return _engine;
        }
    }

    /// <summary>False if this Windows install has no text-recognition language available.</summary>
    public static bool Available => Engine != null;

    /// <summary>
    /// Captures a window's client area, even when other windows cover it. Returns null for minimized
    /// or tiny windows. <paramref name="origin"/> is the client area's top-left corner on screen.
    /// </summary>
    public static Bitmap? CaptureClient(IntPtr hwnd, out System.Drawing.Point origin)
    {
        origin = default;
        if (!Native.IsWindow(hwnd) || Native.IsIconic(hwnd)) return null;
        if (!Native.GetClientRect(hwnd, out var rc)) return null;
        int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
        if (w < 80 || h < 80) return null;

        var p = new Native.POINT();
        Native.ClientToScreen(hwnd, ref p);
        origin = new System.Drawing.Point(p.X, p.Y);

        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        bool ok;
        using (var g = Graphics.FromImage(bmp))
        {
            IntPtr hdc = g.GetHdc();
            try { ok = Native.PrintWindow(hwnd, hdc, Native.PW_CLIENTONLY | Native.PW_RENDERFULLCONTENT); }
            finally { g.ReleaseHdc(hdc); }
        }
        if (!ok) { bmp.Dispose(); return null; }
        return bmp;
    }

    /// <summary>Reads every line of text in a captured window. Bounds are converted to screen pixels.</summary>
    public static async Task<List<ScreenLine>> ReadAsync(Bitmap capture, System.Drawing.Point origin, bool pixelFont = false, double minWidth = 1500)
    {
        var lines = new List<ScreenLine>();
        var engine = Engine;
        if (engine == null) return lines;

        // Roblox shrinks its UI in small (tiled) windows; enlarge so the text is big enough to read.
        int maxDim = (int)OcrEngine.MaxImageDimension;
        double scale = Math.Max(1.0, minWidth / capture.Width);
        if (pixelFont) scale = Math.Max(1.0, Math.Round(scale)); // whole-number scale keeps pixel fonts crisp
        scale = Math.Min(scale, (double)maxDim / Math.Max(capture.Width, capture.Height));
        int w = Math.Max(1, (int)(capture.Width * scale)), h = Math.Max(1, (int)(capture.Height * scale));

        byte[] pixels;
        using (var scaled = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
        {
            using (var g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = pixelFont ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = pixelFont ? PixelOffsetMode.Half : PixelOffsetMode.Default;
                g.DrawImage(capture, 0, 0, w, h);
            }
            var data = scaled.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                pixels = new byte[data.Stride * h];
                Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
                if (data.Stride != w * 4) pixels = Repack(pixels, data.Stride, w, h);
            }
            finally { scaled.UnlockBits(data); }
        }

        using var soft = SoftwareBitmap.CreateCopyFromBuffer(
            CryptographicBuffer.CreateFromByteArray(pixels), BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
        OcrResult result;
        await OcrTurn.WaitAsync();
        try { result = await engine.RecognizeAsync(soft); }
        finally { OcrTurn.Release(); }

        foreach (var line in result.Lines)
        {
            if (line.Words.Count == 0) continue;
            // Buttons side by side can come back as one line ("MY HEROES  STORY  GOT IT"): split it
            // wherever the gap between words is much wider than a space, so each button is its own line.
            double height = line.Words.Max(w => w.BoundingRect.Height);
            var group = new List<OcrWord>();
            foreach (var word in line.Words)
            {
                if (group.Count > 0)
                {
                    var prev = group[^1].BoundingRect;
                    if (word.BoundingRect.X - (prev.X + prev.Width) > height * 2.0) { lines.Add(Join(group, origin, scale)); group.Clear(); }
                }
                group.Add(word);
            }
            lines.Add(Join(group, origin, scale));
        }
        return lines;
    }

    private static ScreenLine Join(List<OcrWord> words, System.Drawing.Point origin, double scale)
    {
        double l = double.MaxValue, t = double.MaxValue, r = 0, b = 0;
        foreach (var word in words)
        {
            var wr = word.BoundingRect;
            l = Math.Min(l, wr.X); t = Math.Min(t, wr.Y);
            r = Math.Max(r, wr.X + wr.Width); b = Math.Max(b, wr.Y + wr.Height);
        }
        return new ScreenLine(string.Join(" ", words.Select(w => w.Text)), new RectangleF(
            (float)(origin.X + l / scale), (float)(origin.Y + t / scale),
            (float)((r - l) / scale), (float)((b - t) / scale)));
    }

    private static byte[] Repack(byte[] src, int stride, int w, int h)
    {
        var dst = new byte[w * 4 * h];
        for (int y = 0; y < h; y++) Buffer.BlockCopy(src, y * stride, dst, y * w * 4, w * 4);
        return dst;
    }

    /// <summary>The "Reconnect" button: a line that says only that word (the message above it says more).</summary>
    public static ScreenLine? FindReconnectButton(IEnumerable<ScreenLine> lines) =>
        lines.FirstOrDefault(l => Normalize(l.Text) == "reconnect");

    /// <summary>True if the window shows Roblox's "press and hold" / "are you human" check.</summary>
    public static bool LooksLikeCaptcha(IEnumerable<ScreenLine> lines)
    {
        string all = string.Join(" ", lines.Select(l => l.Text)).ToLowerInvariant();
        return all.Contains("press and hold") || all.Contains("not a robot") || all.Contains("verify you")
            || all.Contains("verification") || all.Contains("human");
    }

    /// <summary>
    /// True if the window shows "Followed user has left the experience": it was following your main
    /// into its server, but the main wasn't there any more (it dropped or was leaving).
    /// </summary>
    public static bool LooksLikeFollowFailed(IEnumerable<ScreenLine> lines) =>
        lines.Any(l => Normalize(l.Text) is var t && t.Contains("followeduser") && (t.Contains("left") || t.Contains("experience")));

    /// <summary>
    /// True if Roblox is holding the client in line for a full server ("server is full", "in queue",
    /// "waiting for an available server", "position 3 in line"). Such a client is left to wait.
    /// </summary>
    public static bool LooksLikeQueue(IEnumerable<ScreenLine> lines)
    {
        string all = string.Join(" ", lines.Select(l => l.Text)).ToLowerInvariant();
        return all.Contains("queue") || all.Contains("in line") || all.Contains("waiting for an available")
            || all.Contains("waiting for a server") || all.Contains("server is full") || all.Contains("is currently full")
            || (all.Contains("full") && all.Contains("waiting"));
    }

    private static string Normalize(string s) => new string(s.Where(char.IsLetter).ToArray()).ToLowerInvariant();
}

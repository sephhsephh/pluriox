using System.Diagnostics;
using System.IO;
using System.Text;

namespace Pluriox;

/// <summary>
/// Dev-only "--net-test folder": for every running Roblox client, saves what Pluriox can see of its
/// window, the text it reads there, and which log/state it matched. Read-only: clicks nothing.
/// </summary>
public static class NetDiagnostics
{
    public static void Run(string folder)
    {
        Directory.CreateDirectory(folder);
        var report = new StringBuilder();
        report.AppendLine($"OCR available: {ScreenText.Available}");

        var procs = Process.GetProcessesByName("RobloxPlayerBeta");
        var watcher = new ConnectionWatcher();
        var list = new List<(int, DateTime)>();
        foreach (var p in procs) { try { list.Add((p.Id, p.StartTime)); } catch (Exception) { } }
        watcher.Poll(list);

        foreach (var p in procs)
        {
            try
            {
                var net = watcher.Get(p.Id);
                report.AppendLine();
                report.AppendLine($"PID {p.Id}  \"{p.MainWindowTitle}\"  started {p.StartTime:HH:mm:ss}");
                report.AppendLine($"  log: {Path.GetFileName(net?.LogPath ?? "(no match)")}");
                report.AppendLine($"  state: {net?.State}  reason: {net?.Reason}  reconnectable: {net?.Reconnectable}  home: {net?.HomeUserId}  now: {net?.CurrentUserId}  WRONG: {net?.WrongAccount}  kicked276: {net?.KickedElsewhere}");

                IntPtr hwnd = p.MainWindowHandle;
                if (Native.IsIconic(hwnd)) { report.AppendLine("  window: minimized (not captured)"); continue; }
                using var bmp = ScreenText.CaptureClient(hwnd, out var origin);
                if (bmp == null) { report.AppendLine("  window: capture failed"); continue; }
                string png = Path.Combine(folder, $"client_{p.Id}.png");
                bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                report.AppendLine($"  window: {bmp.Width}x{bmp.Height} at {origin.X},{origin.Y}  saved {Path.GetFileName(png)}");

                var lines = ScreenText.ReadAsync(bmp, origin).GetAwaiter().GetResult();
                report.AppendLine($"  text lines: {lines.Count}  reconnect button: {ScreenText.FindReconnectButton(lines)?.Center.ToString() ?? "none"}  captcha: {ScreenText.LooksLikeCaptcha(lines)}");
                foreach (var l in lines.Take(40))
                    report.AppendLine($"    [{l.Bounds.X:0},{l.Bounds.Y:0} {l.Bounds.Width:0}x{l.Bounds.Height:0}] {l.Text}");
            }
            catch (Exception ex) { report.AppendLine($"  error: {ex.Message}"); }
        }
        // Optional sample images (sample*.png in the folder) to check the button finder offline.
        foreach (var file in Directory.GetFiles(folder, "sample*.png"))
        {
            using var img = new System.Drawing.Bitmap(file);
            var lines = ScreenText.ReadAsync(img, new System.Drawing.Point(0, 0)).GetAwaiter().GetResult();
            report.AppendLine();
            report.AppendLine($"{Path.GetFileName(file)} {img.Width}x{img.Height}: reconnect button: {ScreenText.FindReconnectButton(lines)?.Center.ToString() ?? "none"}  captcha: {ScreenText.LooksLikeCaptcha(lines)}");
            foreach (var l in lines) report.AppendLine($"    [{l.Bounds.X:0},{l.Bounds.Y:0} {l.Bounds.Width:0}x{l.Bounds.Height:0}] {l.Text}");
        }
        // Open browser windows: can they be captured, and is there a Play button? (Read-only.)
        foreach (var exe in new[] { "chrome", "msedge", "brave" })
        foreach (var h in Browsers.TopLevelWindows(exe + ".exe"))
        {
            var sb = new StringBuilder(300); Native.GetWindowText(h, sb, sb.Capacity);
            using var shot = ScreenText.CaptureClient(h, out var o);
            if (shot == null) { report.AppendLine($"browser {exe} \"{sb}\": not captured (minimized?)"); continue; }
            long sum = 0; for (int y = 0; y < shot.Height; y += 37) for (int x = 0; x < shot.Width; x += 37) { var c = shot.GetPixel(x, y); sum += c.R + c.G + c.B; }
            shot.Save(Path.Combine(folder, $"browser_{exe}_{h}.png"), System.Drawing.Imaging.ImageFormat.Png);
            report.AppendLine($"browser {exe} \"{sb}\": {shot.Width}x{shot.Height} brightness {sum / Math.Max(1, (shot.Width / 37 + 1) * (shot.Height / 37 + 1) * 3)}  play button: {BrowserPlay.FindPlayButton(shot)?.ToString() ?? "none"}");
        }
        // Optional browser screenshots (play*.png / play*.jpg) to check the Play button finder offline.
        foreach (var file in Directory.GetFiles(folder, "play*.*"))
        {
            using var img = new System.Drawing.Bitmap(file);
            using var argb = new System.Drawing.Bitmap(img.Width, img.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(argb)) g.DrawImage(img, 0, 0, img.Width, img.Height);
            report.AppendLine($"{Path.GetFileName(file)} {img.Width}x{img.Height}: play button at {BrowserPlay.FindPlayButton(argb)?.ToString() ?? "none"}");
        }
        // Game screenshots (game*.png): what Auto Summon would see and click. All read at once, like
        // several clients joining together. (Read-only.)
        var gameFiles = Directory.GetFiles(folder, "game*.png");
        var looks = gameFiles.Select(file => Task.Run(async () =>
        {
            using var img = new System.Drawing.Bitmap(file);
            var argb = new System.Drawing.Bitmap(img.Width, img.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(argb)) g.DrawImage(img, 0, 0, img.Width, img.Height);
            try
            {
                using var snap = await GameSnapshot.FromBitmapAsync(argb, new System.Drawing.Point(0, 0));
                string blobs = Path.GetFileName(file).Contains("pop") ? AnimePixelLegends.DebugPopup(snap) : "";
                string text = Path.GetFileName(file).Contains("popup")
                    ? string.Concat(snap.Lines.Select(l => $"\n    [{l.Bounds.X:0},{l.Bounds.Y:0} {l.Bounds.Width:0}x{l.Bounds.Height:0}] {l.Text}")) : "";
                return $"{Path.GetFileName(file)} {argb.Width}x{argb.Height}: {AnimePixelLegends.Inspect(snap)}{blobs}{text}";
            }
            catch (Exception ex) { return $"{Path.GetFileName(file)}: ERROR {ex.Message}"; }
        })).ToArray();
        foreach (var line in Task.WhenAll(looks).GetAwaiter().GetResult()) report.AppendLine(line);
        File.WriteAllText(Path.Combine(folder, "report.txt"), report.ToString());
    }
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Pluriox;

/// <summary>Toasts, the confirm dialog and preview snapshots.</summary>
public partial class MainWindow
{
    private enum ToastKind { Info, Success, Warning, Error }

    private TaskCompletionSource<bool>? _dialog;

    // ================= Toasts =================

    private void Toast(string message, ToastKind kind)
    {
        var (glyph, color) = kind switch
        {
            ToastKind.Success => ("", Color.FromRgb(0x22, 0xC5, 0x5E)),
            ToastKind.Warning => ("", Color.FromRgb(0xF5, 0x9E, 0x0B)),
            ToastKind.Error => ("", Color.FromRgb(0xEF, 0x44, 0x44)),
            _ => ("", Color.FromRgb(0x8B, 0x5C, 0xF6)),
        };

        var icon = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromArgb(0x33, color.R, color.G, color.B)),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = glyph, FontFamily = (FontFamily)FindResource("Icons"), FontSize = 13,
                Foreground = new SolidColorBrush(color),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var text = new TextBlock
        {
            Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 4, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("Text"),
        };
        var panel = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        panel.Children.Add(icon);
        panel.Children.Add(text);

        var toast = new Border
        {
            Child = panel,
            Padding = new Thickness(12, 10, 14, 10),
            Margin = new Thickness(0, 10, 0, 0),
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x18, 0x1D, 0x2A)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, color.R, color.G, color.B)),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Opacity = 0.45 },
            Opacity = 0,
            Cursor = Cursors.Hand,
        };
        var slide = new TranslateTransform(60, 0);
        toast.RenderTransform = slide;
        ToastHost.Children.Add(toast);
        while (ToastHost.Children.Count > 4) ToastHost.Children.RemoveAt(0);

        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 };
        slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(380)) { EasingFunction = ease });
        Anim.Fade(toast, 1, 250);

        void Dismiss()
        {
            if (!ToastHost.Children.Contains(toast) || !toast.IsHitTestVisible) return;
            toast.IsHitTestVisible = false;
            slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(60, TimeSpan.FromMilliseconds(250)));
            Anim.Fade(toast, 0, 250, () => ToastHost.Children.Remove(toast));
        }
        toast.MouseLeftButtonUp += (_, _) => Dismiss();
        var life = new DispatcherTimer { Interval = TimeSpan.FromSeconds(kind == ToastKind.Warning ? 7 : message.Length > 90 ? 6 : 3.8) };
        life.Tick += (_, _) => { life.Stop(); Dismiss(); };
        life.Start();
    }

    // ================= Confirm dialog =================

    /// <summary>Shows the in-app confirm dialog. If <paramref name="checkText"/> is set, a toggle is shown (read DialogCheck afterwards).</summary>
    private Task<bool> ConfirmAsync(string title, string message, string confirmText, bool danger, string? checkText = null)
    {
        _dialog?.TrySetResult(false);
        _dialog = new TaskCompletionSource<bool>();

        DialogTitle.Text = title;
        DialogMessage.Text = message;
        DialogConfirm.Content = confirmText;
        DialogConfirm.Style = (Style)FindResource(danger ? "DangerBtn" : "Primary");
        DialogCheck.IsChecked = false;
        DialogCheck.Visibility = checkText == null ? Visibility.Collapsed : Visibility.Visible;
        DialogCheckText.Text = checkText ?? "";
        var c = danger ? Color.FromRgb(0xEF, 0x44, 0x44) : Color.FromRgb(0x8B, 0x5C, 0xF6);
        DialogIcon.Text = danger ? "" : "";
        DialogIcon.Foreground = new SolidColorBrush(c);
        DialogIconBg.Background = new SolidColorBrush(Color.FromArgb(0x26, c.R, c.G, c.B));

        DialogLayer.Visibility = Visibility.Visible;
        DialogDim.Opacity = 0;
        Anim.Fade(DialogDim, 1, 200);
        var scale = (ScaleTransform)DialogCard.RenderTransform;
        var pop = new DoubleAnimation(0.9, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 } };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        DialogCard.Opacity = 0;
        Anim.Fade(DialogCard, 1, 200);

        return _dialog.Task;
    }

    private void CloseDialog(bool result)
    {
        var tcs = _dialog;
        _dialog = null;
        Anim.Fade(DialogDim, 0, 160);
        Anim.Fade(DialogCard, 0, 160, () => { if (_dialog == null) DialogLayer.Visibility = Visibility.Collapsed; });
        tcs?.TrySetResult(result);
    }

    private void DialogConfirm_Click(object sender, RoutedEventArgs e) => CloseDialog(true);
    private void DialogCancel_Click(object sender, RoutedEventArgs e) => CloseDialog(false);
    private void DialogDim_Click(object sender, MouseButtonEventArgs e) => CloseDialog(false);

    // ================= Preview snapshots (dev only) =================

    private static void SaveSnapshot(FrameworkElement el, string path)
    {
        var dpi = VisualTreeHelper.GetDpi(el);
        var bmp = new RenderTargetBitmap((int)(el.ActualWidth * dpi.DpiScaleX), (int)(el.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(el);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}

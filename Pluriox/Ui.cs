using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Pluriox;

/// <summary>Click ripple for buttons. The button template must contain a Canvas named "RippleHost".</summary>
public static class Ripple
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(Ripple), new PropertyMetadata(false, OnChanged));

    public static bool GetIsEnabled(DependencyObject o) => (bool)o.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject o, bool v) => o.SetValue(IsEnabledProperty, v);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ButtonBase b) return;
        b.PreviewMouseLeftButtonDown -= Down;
        if ((bool)e.NewValue) b.PreviewMouseLeftButtonDown += Down;
    }

    private static void Down(object sender, MouseButtonEventArgs e)
    {
        var button = (Control)sender;
        if (button.Template?.FindName("RippleHost", button) is not Canvas host) return;

        var p = e.GetPosition(host);
        double size = Math.Max(host.ActualWidth, host.ActualHeight) * 2.4;
        var scale = new ScaleTransform(0, 0);
        var dot = new Ellipse
        {
            Width = size,
            Height = size,
            Fill = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = scale,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(dot, p.X - size / 2);
        Canvas.SetTop(dot, p.Y - size / 2);
        host.Children.Add(dot);

        var dur = TimeSpan.FromMilliseconds(600);
        var grow = new DoubleAnimation(0, 1, dur) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        var fade = new DoubleAnimation(1, 0, dur) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) => host.Children.Remove(dot);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        dot.BeginAnimation(UIElement.OpacityProperty, fade);
    }
}

/// <summary>Small animation helpers used from code.</summary>
public static class Anim
{
    private static readonly IEasingFunction Out = new CubicEase { EasingMode = EasingMode.EaseOut };

    /// <summary>Fade in and slide up, optionally after a delay.</summary>
    public static void SlideIn(UIElement el, int delayMs = 0, double fromY = 18)
    {
        var t = new TranslateTransform(0, fromY);
        el.RenderTransform = t;
        el.Opacity = 0;
        var begin = TimeSpan.FromMilliseconds(delayMs);
        var dur = TimeSpan.FromMilliseconds(450);
        t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, dur) { BeginTime = begin, EasingFunction = Out });
        el.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, dur) { BeginTime = begin, EasingFunction = Out });
    }

    /// <summary>Fade out and slide right, then run <paramref name="done"/>.</summary>
    public static void SlideOut(UIElement? el, Action done)
    {
        if (el == null) { done(); return; }
        var t = new TranslateTransform();
        el.RenderTransform = t;
        el.IsHitTestVisible = false;
        var dur = TimeSpan.FromMilliseconds(240);
        var fade = new DoubleAnimation(0, dur);
        fade.Completed += (_, _) => done();
        t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(30, dur) { EasingFunction = Out });
        el.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>Quick scale "pop" to draw attention to a changed value.</summary>
    public static void Pop(UIElement el)
    {
        var s = new ScaleTransform(1, 1);
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        el.RenderTransform = s;
        var a = new DoubleAnimation(1.25, 1, TimeSpan.FromMilliseconds(400))
        {
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.8 },
        };
        s.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        s.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    public static void Fade(UIElement el, double to, int ms, Action? done = null)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Out };
        if (done != null) a.Completed += (_, _) => done();
        el.BeginAnimation(UIElement.OpacityProperty, a);
    }
}

public sealed class InverseBoolToVis : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace NetToolkits.Controls;

/// <summary>Shared, short UI transitions used across modules.</summary>
public static class Anim
{
    private static readonly Duration Short = new(TimeSpan.FromMilliseconds(180));
    private static readonly Duration Medium = new(TimeSpan.FromMilliseconds(260));

    private static readonly CubicEase Ease = new() { EasingMode = EasingMode.EaseOut };

    public static bool Enabled { get; set; } = true;

    public static bool RespectSystemSetting
    {
        get
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop\WindowMetrics");
                return key?.GetValue("MinAnimate")?.ToString() == "1";
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>Fade + slight upward slide; used when switching pages or showing cards.</summary>
    public static void FadeIn(UIElement element, double fromOffset = 8)
    {
        if (!Enabled) return;
        if (element.RenderTransform is not TranslateTransform translate)
        {
            translate = new TranslateTransform();
            element.RenderTransform = translate;
        }
        element.Opacity = 0;
        translate.Y = fromOffset;
        var fade = new DoubleAnimation(0, 1, Short) { EasingFunction = Ease };
        var slide = new DoubleAnimation(fromOffset, 0, Short) { EasingFunction = Ease };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    /// <summary>Staggered fade for list / card children.</summary>
    public static void Stagger(UIElement element, int index, double stepMs = 30, double unitMs = 150)
    {
        if (!Enabled) return;
        var delay = TimeSpan.FromMilliseconds(index * stepMs);
        var duration = new Duration(TimeSpan.FromMilliseconds(unitMs));
        element.Opacity = 0;
        element.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, duration) { BeginTime = delay, EasingFunction = Ease });
    }

    public static void Pulse(UIElement element)
    {
        if (!Enabled) return;
        var scale = element.RenderTransform as ScaleTransform;
        if (scale == null)
        {
            scale = new ScaleTransform(1, 1);
            element.RenderTransform = scale;
            element.RenderTransformOrigin = new Point(0.5, 0.5);
        }
        var anim = new DoubleAnimation(1, 1.06, TimeSpan.FromMilliseconds(120))
        {
            AutoReverse = true,
            EasingFunction = Ease,
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    public static void Highlight(Brush brushTarget, Color to, FrameworkElement element, DependencyProperty property)
    {
        if (!Enabled) return;
        var from = (Color)element.GetValue(property);
        var animation = new ColorAnimation(from, to, Medium) { EasingFunction = Ease };
        var brush = new SolidColorBrush(from);
        element.SetValue(property, brush);
        brush.BeginAnimation(SolidColorBrush.ColorProperty, animation);
    }
}

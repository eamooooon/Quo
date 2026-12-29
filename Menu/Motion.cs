using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CodexBar.Windows.Menu;

/// Shared motion primitives for GPU-composited WPF transitions (cubic-bezier splines & subtle spring bounce).
public static class Motion
{
    /// Smooth Apple-like ease-out curve: fast departure, silky deceleration (0.16, 1, 0.3, 1).
    public static KeySpline EaseOutExpo() => new(0.16, 1.0, 0.30, 1.0);

    /// Gentle spring ease-out with slight overshoot for sliding pills and vertical pop-in.
    public static IEasingFunction SubtleBounce(double amplitude = 0.28) =>
        new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = amplitude };

    public static DoubleAnimation Spring(double from, double to, int durationMs, double amplitude = 0.26, int delayMs = 0) =>
        new(from, to, TimeSpan.FromMilliseconds(durationMs))
        {
            BeginTime = delayMs > 0 ? TimeSpan.FromMilliseconds(delayMs) : TimeSpan.Zero,
            EasingFunction = SubtleBounce(amplitude),
        };

    public static DoubleAnimationUsingKeyFrames Spline(
        double from,
        double to,
        int durationMs,
        KeySpline spline,
        int delayMs = 0)
    {
        var anim = new DoubleAnimationUsingKeyFrames
        {
            BeginTime = delayMs > 0 ? TimeSpan.FromMilliseconds(delayMs) : TimeSpan.Zero,
        };
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durationMs)), spline));
        return anim;
    }

    /// Plays a directional horizontal slide + gentle fade on a container (e.g. switching provider tabs).
    public static void PlayDirectionalSlide(FrameworkElement target, int direction, double distance = 18, int durationMs = 260)
    {
        var translate = EnsureTranslate(target);
        target.Opacity = 0;

        var fade = Spline(0, 1, Math.Min(210, durationMs), EaseOutExpo());
        target.BeginAnimation(UIElement.OpacityProperty, fade);

        if (direction != 0)
        {
            var startX = direction > 0 ? distance : -distance;
            translate.X = startX;
            translate.BeginAnimation(TranslateTransform.XProperty, Spline(startX, 0, durationMs, EaseOutExpo()));
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = 0;
        }
        else
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.X = 0;
            translate.Y = 10;
            translate.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(durationMs))
                {
                    EasingFunction = SubtleBounce(0.24),
                });
        }
    }

    /// Staggered spring-bounce entrance for child blocks inside a card or overview list.
    public static void PlayStaggeredBounce(
        IReadOnlyList<FrameworkElement> items,
        int staggerMs = 28,
        double offsetY = 10,
        double amplitude = 0.28,
        int durationMs = 310)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var el = items[i];
            var delay = Math.Min(i * staggerMs, 170);
            var (translate, scale) = EnsureTranslateScale(el);
            el.RenderTransformOrigin = new Point(0.5, 0.5);
            el.Opacity = 0;
            translate.Y = offsetY;
            scale.ScaleX = 0.975;
            scale.ScaleY = 0.975;

            var delaySpan = TimeSpan.FromMilliseconds(delay);
            el.BeginAnimation(UIElement.OpacityProperty, Spline(0, 1, 210, EaseOutExpo(), delay));
            translate.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(offsetY, 0, TimeSpan.FromMilliseconds(durationMs))
                {
                    BeginTime = delaySpan,
                    EasingFunction = SubtleBounce(amplitude),
                });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, Spline(0.975, 1.0, 260, EaseOutExpo(), delay));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Spline(0.975, 1.0, 260, EaseOutExpo(), delay));
        }
    }

    /// Quick tactile spring pop on a newly selected icon or badge.
    public static void PlayIconPop(FrameworkElement target)
    {
        var (_, scale) = EnsureTranslateScale(target);
        target.RenderTransformOrigin = new Point(0.5, 0.5);
        var duration = TimeSpan.FromMilliseconds(260);
        var ease = SubtleBounce(0.45);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.84, 1.0, duration) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.84, 1.0, duration) { EasingFunction = ease });
    }

    private static TranslateTransform EnsureTranslate(FrameworkElement target)
    {
        if (target.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
        {
            return existing;
        }
        var translate = new TranslateTransform();
        target.RenderTransform = translate;
        return translate;
    }

    private static (TranslateTransform Translate, ScaleTransform Scale) EnsureTranslateScale(FrameworkElement target)
    {
        if (target.RenderTransform is TransformGroup group && !group.IsFrozen
            && group.Children.Count >= 2
            && group.Children[0] is ScaleTransform s
            && group.Children[1] is TranslateTransform t)
        {
            return (t, s);
        }
        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform();
        var tg = new TransformGroup();
        tg.Children.Add(scale);
        tg.Children.Add(translate);
        target.RenderTransform = tg;
        return (translate, scale);
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using CodexBar.Windows.Platform;

namespace CodexBar.Windows.Menu;

/// Flyout surface: uses Win11 native Acrylic backdrop + DWM rounded corners/shadow when available,
/// falling back to a layered rounded border with a WPF drop shadow on older Windows builds.
public sealed class FlyoutSurface : Grid
{
    public const double ShadowMargin = 18;
    public const double CornerRadiusValue = 14;
    public static double EffectiveShadowMargin => WindowEffects.SupportsSystemBackdrop ? 0 : ShadowMargin;

    private readonly bool usesNativeBackdrop;
    private readonly Border? shadow;
    private readonly Border surface;

    public FlyoutSurface(Thickness padding)
    {
        this.usesNativeBackdrop = WindowEffects.SupportsSystemBackdrop;
        if (this.usesNativeBackdrop)
        {
            this.surface = new Border
            {
                Padding = padding,
                BorderThickness = new Thickness(0),
            };
            this.Children.Add(this.surface);
        }
        else
        {
            this.Margin = new Thickness(ShadowMargin);
            var radius = new CornerRadius(CornerRadiusValue);
            this.shadow = new Border { CornerRadius = radius, IsHitTestVisible = false };
            this.surface = new Border { CornerRadius = radius, BorderThickness = new Thickness(1), Padding = padding };
            this.surface.SizeChanged += (_, args) => this.surface.Clip = new RectangleGeometry(
                new Rect(args.NewSize), CornerRadiusValue, CornerRadiusValue);
            this.Children.Add(this.shadow);
            this.Children.Add(this.surface);
        }
        this.Apply(Palette.Current);
    }

    public UIElement? Content
    {
        get => this.surface.Child;
        set => this.surface.Child = value;
    }

    public void Apply(Palette palette)
    {
        if (this.usesNativeBackdrop)
        {
            // Keep surface transparent (still hit-testable) so SetWindowCompositionAttribute acrylic tint renders cleanly.
            this.surface.Background = Brushes.Transparent;
            return;
        }
        var tint = Palette.Brush(palette.MenuBackground);
        this.surface.Background = tint;
        this.surface.BorderBrush = Palette.Brush(palette.MenuBorder);
        if (this.shadow != null)
        {
            this.shadow.Background = tint;
            this.shadow.Effect = new DropShadowEffect
            {
                BlurRadius = 26,
                ShadowDepth = 6,
                Direction = 270,
                Color = Colors.Black,
                Opacity = palette.IsDark ? 0.5 : 0.22,
                RenderingBias = RenderingBias.Quality,
            };
        }
    }
}

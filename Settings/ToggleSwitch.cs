using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CodexBar.Windows.Platform;

namespace CodexBar.Windows.Settings;

/// Windows 11 Fluent Design toggle switch (40x20 track, outlined off-state, accent on-state).
public sealed class ToggleSwitch : FrameworkElement
{
    private const double TrackWidth = 40;
    private const double TrackHeight = 20;
    private bool isOn;
    private bool isHovered;

    public ToggleSwitch(bool isOn)
    {
        this.isOn = isOn;
        this.Width = TrackWidth;
        this.Height = TrackHeight;
        this.Cursor = Cursors.Hand;
        this.Focusable = true;
        this.VerticalAlignment = VerticalAlignment.Center;
    }

    public event Action<bool>? Toggled;

    public bool IsOn
    {
        get => this.isOn;
        set
        {
            if (this.isOn == value)
            {
                return;
            }
            this.isOn = value;
            this.InvalidateVisual();
        }
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        this.isHovered = true;
        this.InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        this.isHovered = false;
        this.InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!this.IsEnabled)
        {
            return;
        }
        this.IsOn = !this.IsOn;
        this.Toggled?.Invoke(this.IsOn);
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (!this.IsEnabled)
        {
            return;
        }
        if (e.Key is Key.Space or Key.Enter)
        {
            this.IsOn = !this.IsOn;
            this.Toggled?.Invoke(this.IsOn);
            e.Handled = true;
        }
    }

    protected override void OnRender(DrawingContext context)
    {
        var palette = Palette.Current;
        var opacity = this.IsEnabled ? 1.0 : 0.4;
        context.PushOpacity(opacity);

        var radius = TrackHeight / 2;
        if (this.isOn)
        {
            var fill = this.isHovered
                ? Color.FromArgb(0xE6, palette.Accent.R, palette.Accent.G, palette.Accent.B)
                : palette.Accent;
            context.DrawRoundedRectangle(Palette.Brush(fill), null, new Rect(0, 0, TrackWidth, TrackHeight), radius, radius);
            var knobRadius = this.isHovered ? 6.5 : 6.0;
            var knobX = TrackWidth - radius;
            context.DrawEllipse(Palette.Brush(palette.AccentForeground), null, new Point(knobX, radius), knobRadius, knobRadius);
        }
        else
        {
            var bg = this.isHovered
                ? (palette.IsDark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0D, 0x00, 0x00, 0x00))
                : Colors.Transparent;
            var strokeColor = palette.IsDark
                ? Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x80, 0x00, 0x00, 0x00);
            var pen = new Pen(Palette.Brush(strokeColor), 1.0);
            context.DrawRoundedRectangle(Palette.Brush(bg), pen, new Rect(0.5, 0.5, TrackWidth - 1, TrackHeight - 1), radius - 0.5, radius - 0.5);
            var knobColor = palette.IsDark
                ? Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x9E, 0x00, 0x00, 0x00);
            var knobRadius = this.isHovered ? 6.5 : 6.0;
            context.DrawEllipse(Palette.Brush(knobColor), null, new Point(radius, radius), knobRadius, knobRadius);
        }

        context.Pop();
    }
}

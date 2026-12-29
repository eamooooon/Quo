using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CodexBar.Windows.Platform;
using CodexBar.Windows.Presentation;
using static CodexBar.Windows.Localization;

namespace CodexBar.Windows.Menu;

/// Port of `InlineUsageDashboardContent`: two-column KPIs, then the daily token grid in place of the Mac mini bars.
public static class InlineDashboardView
{
    /// `openDetails` receives `(startDate, endDate)`, or `(null, null)` to close details.
    public static FrameworkElement Build(
        InlineDashboardModel model,
        Color barColor,
        Palette palette,
        Action<DateTime?, DateTime?>? openDetails = null,
        Action<string>? changeScope = null,
        Action<TokenActivityGrid>? onGridCreated = null)
    {
        var root = new StackPanel();
        if (model.Scope != null && changeScope != null)
        {
            root.Children.Add(ScopeToggle(model.Scope, model.ScopeOptions, palette, changeScope));
        }
        var grid = new UniformGrid { Columns = 2 };
        foreach (var kpi in model.Kpis)
        {
            var block = new StackPanel { Margin = new Thickness(0, 0, 8, 6), Background = Brushes.Transparent };
            if (!string.IsNullOrEmpty(kpi.ToolTip))
            {
                block.ToolTip = kpi.ToolTip;
            }
            block.Children.Add(MenuElements.Text(kpi.Title, Typography.Caption - 1, palette.Secondary));
            block.Children.Add(MenuElements.Text(kpi.Value, kpi.Emphasis ? Typography.Headline : Typography.Subheadline, palette.Primary, FontWeights.SemiBold));
            grid.Children.Add(block);
        }
        root.Children.Add(grid);

        if (model.Activity.Any(day => day.Tokens > 0))
        {
            root.Children.Add(ActivitySection(model, barColor, palette, openDetails, onGridCreated));
        }

        if (model.DetailLines.Count > 0)
        {
            var details = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            foreach (var line in model.DetailLines)
            {
                var text = MenuElements.Text(line, Typography.Caption, palette.Secondary);
                text.Margin = new Thickness(0, 0, 0, 3);
                text.ToolTip = line;
                details.Children.Add(text);
            }
            root.Children.Add(details);
        }
        return root;
    }

    /// "Usage scope" with a Win11 Fluent segmented pill matching the top provider switcher.
    private static FrameworkElement ScopeToggle(
        string scope,
        IReadOnlyList<(string Key, string Label)>? customOptions,
        Palette palette,
        Action<string> changeScope)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = MenuElements.Text(L("windows_usage_scope"), Typography.Caption - 1, palette.Secondary);
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);

        var selectedBg = palette.IsDark
            ? Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF);
        var selectedBorder = palette.IsDark
            ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x1A, 0x00, 0x00, 0x00);

        var options = customOptions ?? new (string Key, string Label)[]
        {
            (CodexBar.Windows.Data.CodexHistoryScope.Current, L("windows_scope_current")),
            (CodexBar.Windows.Data.CodexHistoryScope.All, L("windows_scope_all")),
        };

        var compact = options.Count > 2;
        var segments = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (key, title) in options)
        {
            var selected = string.Equals(scope, key, StringComparison.OrdinalIgnoreCase);
            var text = MenuElements.Text(
                title,
                Typography.Caption - 1,
                selected ? palette.Primary : palette.Secondary,
                FontWeights.Normal);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.VerticalAlignment = VerticalAlignment.Center;
            var segment = new Border
            {
                MinWidth = compact ? 0 : 54,
                Height = 22,
                Padding = new Thickness(compact ? 7 : 9, 0, compact ? 7 : 9, 0),
                CornerRadius = new CornerRadius(5),
                Background = selected ? Palette.Brush(selectedBg) : Brushes.Transparent,
                BorderBrush = selected ? Palette.Brush(selectedBorder) : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Child = text,
                Cursor = Cursors.Hand,
            };
            if (!selected)
            {
                segment.MouseEnter += (_, _) => segment.Background = Palette.Brush(palette.NavHoverBackground);
                segment.MouseLeave += (_, _) => segment.Background = Brushes.Transparent;
                segment.MouseLeftButtonUp += (_, args) =>
                {
                    args.Handled = true;
                    changeScope(key);
                };
            }
            segments.Children.Add(segment);
        }
        var host = new Border
        {
            CornerRadius = new CornerRadius(7),
            Background = Palette.Brush(palette.IsDark
                ? Color.FromArgb(0x26, 0x00, 0x00, 0x00)
                : Color.FromArgb(0x0A, 0x00, 0x00, 0x00)),
            BorderBrush = Palette.Brush(palette.CardBorder),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            Child = segments,
        };
        Grid.SetColumn(host, 1);
        row.Children.Add(host);
        return row;
    }

    /// "Daily tokens" title with the hovered day (or the grid's total) on the right, then the grid.
    private static FrameworkElement ActivitySection(
        InlineDashboardModel model,
        Color barColor,
        Palette palette,
        Action<DateTime?, DateTime?>? openDetails,
        Action<TokenActivityGrid>? onGridCreated)
    {
        var section = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var header = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.Children.Add(MenuElements.Text(L("windows_daily_tokens"), Typography.Caption - 1, palette.Secondary));
        var summary = MenuElements.Text(" ", Typography.Caption - 1, palette.Secondary);
        summary.HorizontalAlignment = HorizontalAlignment.Right;
        summary.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(summary, 1);
        header.Children.Add(summary);
        section.Children.Add(header);

        var grid = new TokenActivityGrid(model.Activity, barColor, palette);
        onGridCreated?.Invoke(grid);
        string Total()
        {
            var start = grid.FirstVisibleDay();
            var end = grid.LastVisibleDay();
            return $"{start.Month}.{start.Day}–{end.Month}.{end.Day} · {L("windows_tokens", UsageFormatter.TokenCountString(grid.VisibleTokens))}";
        }
        grid.SizeChanged += (_, _) => summary.Text = Total();
        grid.RangeChanged += () => summary.Text = Total();
        grid.HoverChanged += day =>
        {
            if (day == null)
            {
                summary.Text = Total();
                return;
            }
            var cost = day.Cost is { } value ? UsageFormatter.CurrencyString(value, model.CurrencyCode ?? "USD") : "—";
            var tokens = L("windows_tokens", UsageFormatter.TokenCountString(day.Tokens));
            summary.Text = day.Estimated
                ? $"{day.Date.Year}.{day.Date.Month}.{day.Date.Day} · {tokens} · {L("windows_estimated")}"
                : $"{day.Date.Year}.{day.Date.Month}.{day.Date.Day} · {cost} · {tokens}";
        };
        grid.DragRangeChanged += (start, end, tokens) =>
        {
            summary.Text = $"{start.Month}.{start.Day}–{end.Month}.{end.Day} · {L("windows_tokens", UsageFormatter.TokenCountString(tokens))}";
        };
        if (openDetails != null)
        {
            grid.Cursor = Cursors.Hand;
            grid.SelectionChanged += (start, end) => openDetails(start, end);
        }
        section.Children.Add(grid);
        return section;
    }
}

/// GitHub-style contribution grid: one column per week, one row per weekday, as many recent weeks as fit.
public sealed class TokenActivityGrid : FrameworkElement
{
    private const double Cell = 8;
    private const double Gap = 2;
    private const double LabelHeight = 13;
    private static readonly double[] LevelOpacity = { 0.28, 0.5, 0.75, 1.0 };

    private readonly Dictionary<DateTime, InlineDashboardModel.ActivityDay> days;
    private readonly Color tint;
    private readonly Palette palette;
    private readonly DateTime today;
    private readonly DayOfWeek firstDay = Culture.DateTimeFormat.FirstDayOfWeek;
    private readonly DateTime earliest;
    private DateTime? hovered;
    private DateTime? selectedStart;
    private DateTime? selectedEnd;
    private DateTime? dragAnchor;
    private DateTime? dragCurrent;
    /// Weeks scrolled back from the current week (0 = newest column is this week).
    private int weekOffset;

    public TokenActivityGrid(IReadOnlyList<InlineDashboardModel.ActivityDay> activity, Color tint, Palette palette)
    {
        this.days = activity.ToDictionary(day => day.Date.Date);
        this.tint = tint;
        this.palette = palette;
        this.today = DateTime.Today;
        // Like GitHub, a full year is always reachable, further back when older data exists.
        var yearAgo = this.today.AddDays(-364);
        var oldestData = this.days.Values.Where(day => day.Tokens > 0).Select(day => day.Date).DefaultIfEmpty(yearAgo).Min();
        this.earliest = oldestData < yearAgo ? oldestData : yearAgo;
        this.Height = 7 * (Cell + Gap) - Gap + LabelHeight;
    }

    public event Action<InlineDashboardModel.ActivityDay?>? HoverChanged;

    public event Action<DateTime, DateTime, long>? DragRangeChanged;

    public event Action<DateTime?, DateTime?>? SelectionChanged;

    /// Raised when scrolling moves the visible weeks.
    public event Action? RangeChanged;

    public void ClearSelection()
    {
        if (this.selectedStart == null && this.selectedEnd == null && this.dragAnchor == null)
        {
            return;
        }
        this.selectedStart = null;
        this.selectedEnd = null;
        this.dragAnchor = null;
        this.dragCurrent = null;
        this.InvalidateVisual();
    }

    public long VisibleTokens
    {
        get
        {
            var start = this.FirstVisibleDay();
            var end = this.LastVisibleDay();
            return this.days.Values.Where(day => day.Date >= start && day.Date <= end).Sum(day => day.Tokens);
        }
    }

    public DateTime FirstVisibleDay() =>
        this.today.AddDays(-this.Row(this.today)).AddDays(-7 * (this.Columns - 1 + this.weekOffset));

    public DateTime LastVisibleDay()
    {
        var end = this.FirstVisibleDay().AddDays(7 * this.Columns - 1);
        return end > this.today ? this.today : end;
    }

    private int Columns => Math.Max(1, (int)Math.Floor((this.ActualWidth + Gap) / (Cell + Gap)));

    private int Row(DateTime date) => ((int)date.DayOfWeek - (int)this.firstDay + 7) % 7;

    /// How far back the grid can scroll: until the week holding the earliest day is the leftmost column.
    private int MaxWeekOffset
    {
        get
        {
            var currentWeek = this.today.AddDays(-this.Row(this.today));
            var earliestWeek = this.earliest.AddDays(-this.Row(this.earliest));
            var weeks = (int)((currentWeek - earliestWeek).TotalDays / 7) + 1;
            return Math.Max(0, weeks - this.Columns);
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var next = Math.Clamp(this.weekOffset + (e.Delta > 0 ? 2 : -2), 0, this.MaxWeekOffset);
        if (next == this.weekOffset)
        {
            return;
        }
        e.Handled = true;
        this.weekOffset = next;
        this.hovered = this.DateAt(e.GetPosition(this));
        this.InvalidateVisual();
        this.RangeChanged?.Invoke();
        this.HoverChanged?.Invoke(this.hovered is { } date ? this.DayFor(date) : null);
    }

    private DateTime? DateAt(Point position)
    {
        var column = (int)Math.Floor(position.X / (Cell + Gap));
        var row = (int)Math.Floor(position.Y / (Cell + Gap));
        if (column < 0 || column >= this.Columns || row < 0 || row > 6)
        {
            return null;
        }
        var date = this.FirstVisibleDay().AddDays(column * 7 + row);
        return date > this.today ? null : date;
    }

    private InlineDashboardModel.ActivityDay DayFor(DateTime date) =>
        this.days.TryGetValue(date, out var day) ? day : new InlineDashboardModel.ActivityDay(date, 0, null);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (this.DateAt(e.GetPosition(this)) is { } date)
        {
            e.Handled = true;
            this.dragAnchor = date;
            this.dragCurrent = date;
            this.CaptureMouse();
            this.InvalidateVisual();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var date = this.DateAt(e.GetPosition(this));
        if (this.dragAnchor is { } anchor)
        {
            if (date is { } cur && cur != this.dragCurrent)
            {
                this.dragCurrent = cur;
                this.InvalidateVisual();
                var (s, en) = anchor <= cur ? (anchor, cur) : (cur, anchor);
                if (s == en)
                {
                    this.HoverChanged?.Invoke(this.DayFor(s));
                }
                else
                {
                    var total = this.days.Values.Where(d => d.Date >= s && d.Date <= en).Sum(d => d.Tokens);
                    this.DragRangeChanged?.Invoke(s, en, total);
                }
            }
            return;
        }
        if (date != this.hovered)
        {
            this.hovered = date;
            this.InvalidateVisual();
            this.HoverChanged?.Invoke(date is { } value ? this.DayFor(value) : null);
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (this.dragAnchor != null)
        {
            return;
        }
        this.hovered = null;
        this.InvalidateVisual();
        this.HoverChanged?.Invoke(null);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (this.IsMouseCaptured)
        {
            this.ReleaseMouseCapture();
        }
        if (this.dragAnchor is not { } anchor)
        {
            return;
        }
        var end = this.DateAt(e.GetPosition(this)) ?? this.dragCurrent ?? anchor;
        this.dragAnchor = null;
        this.dragCurrent = null;
        e.Handled = true;

        var (start, finish) = anchor <= end ? (anchor, end) : (end, anchor);
        if (start == finish && this.selectedStart == start && this.selectedEnd == finish)
        {
            this.selectedStart = null;
            this.selectedEnd = null;
            this.InvalidateVisual();
            this.SelectionChanged?.Invoke(null, null);
            return;
        }

        this.selectedStart = start;
        this.selectedEnd = finish;
        this.InvalidateVisual();
        this.SelectionChanged?.Invoke(start, finish);
    }

    /// Quartile cut points over the non-zero days, like GitHub's contribution levels.
    private long[] Thresholds()
    {
        var values = this.days.Values.Where(day => day.Tokens > 0).Select(day => day.Tokens).OrderBy(value => value).ToArray();
        if (values.Length == 0)
        {
            return new long[] { 1, 1, 1 };
        }
        long At(double fraction) => values[Math.Clamp((int)Math.Ceiling(fraction * values.Length) - 1, 0, values.Length - 1)];
        return new[] { At(0.25), At(0.5), At(0.75) };
    }

    protected override void OnRender(DrawingContext context)
    {
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, this.ActualWidth, this.ActualHeight));
        var thresholds = this.Thresholds();
        var empty = new SolidColorBrush(this.palette.Fill);
        var levels = LevelOpacity
            .Select(opacity => new SolidColorBrush(Color.FromArgb((byte)(255 * opacity), this.tint.R, this.tint.G, this.tint.B)))
            .ToArray();
        var start = this.FirstVisibleDay();
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var lastLabelColumn = -10;

        DateTime? activeStart = null;
        DateTime? activeEnd = null;
        if (this.dragAnchor is { } da && this.dragCurrent is { } dc)
        {
            (activeStart, activeEnd) = da <= dc ? (da, dc) : (dc, da);
        }
        else if (this.selectedStart is { } ss && this.selectedEnd is { } se)
        {
            (activeStart, activeEnd) = (ss, se);
        }

        var hasRange = activeStart.HasValue && activeEnd.HasValue;
        var isMultiRange = hasRange && activeStart!.Value < activeEnd!.Value;
        var selectedPen = new Pen(new SolidColorBrush(this.palette.Primary), 1.25);
        var hoverPen = new Pen(new SolidColorBrush(this.palette.Secondary), 1);

        for (var column = 0; column < this.Columns; column++)
        {
            var weekStart = start.AddDays(column * 7);
            for (var row = 0; row < 7; row++)
            {
                var date = weekStart.AddDays(row);
                if (date > this.today)
                {
                    break;
                }
                var tokens = this.days.TryGetValue(date, out var day) ? day.Tokens : 0;
                var brush = tokens <= 0 ? empty
                    : tokens <= thresholds[0] ? levels[0]
                    : tokens <= thresholds[1] ? levels[1]
                    : tokens <= thresholds[2] ? levels[2]
                    : levels[3];

                var inRange = hasRange && date >= activeStart!.Value && date <= activeEnd!.Value;
                var rect = new Rect(column * (Cell + Gap), row * (Cell + Gap), Cell, Cell);

                if (isMultiRange && !inRange)
                {
                    context.PushOpacity(0.26);
                    context.DrawRoundedRectangle(brush, null, rect, 2, 2);
                    context.Pop();
                }
                else
                {
                    context.DrawRoundedRectangle(brush, null, rect, 2, 2);
                }

                if (inRange && (!isMultiRange || date == activeStart!.Value || date == activeEnd!.Value))
                {
                    context.DrawRoundedRectangle(null, selectedPen, rect, 2, 2);
                }
                else if (date == this.hovered && !isMultiRange)
                {
                    context.DrawRoundedRectangle(null, hoverPen, rect, 2, 2);
                }
            }
            // Month label under the first column that starts in a new month.
            var monthStart = Enumerable.Range(0, 7).Select(offset => weekStart.AddDays(offset)).FirstOrDefault(date => date.Day == 1);
            if ((column == 0 || monthStart != default) && column - lastLabelColumn >= 4)
            {
                var labelDate = monthStart != default ? monthStart : weekStart;
                var label = new FormattedText(
                    labelDate.ToString("MMM", Culture),
                    Culture,
                    FlowDirection.LeftToRight,
                    new Typeface(Typography.Family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                    9,
                    new SolidColorBrush(this.palette.Tertiary),
                    dpi);
                if (column * (Cell + Gap) + label.Width <= this.ActualWidth)
                {
                    context.DrawText(label, new Point(column * (Cell + Gap), 7 * (Cell + Gap) + 1));
                    lastLabelColumn = column;
                }
            }
        }
    }
}

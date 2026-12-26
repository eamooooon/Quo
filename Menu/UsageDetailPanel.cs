using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CodexBar.Windows.Data;
using CodexBar.Windows.Platform;
using CodexBar.Windows.Presentation;
using static CodexBar.Windows.Localization;

namespace CodexBar.Windows.Menu;

/// Expanded usage beside the menu, opened from a day in the card's token grid: that day's total and models, then
/// (for Codex) every session's usage on that day from the local session index.
public sealed class UsageDetailPanel : Border
{
    private const double PanelWidth = 360;
    private const int SessionPageSize = 20;

    private readonly ProviderCatalogEntry entry;
    private readonly CostPayload cost;
    private readonly UsageStore store;
    private readonly Palette palette;
    private readonly Color barColor;
    private readonly string currency;
    private readonly StackPanel dayHost = new();
    private readonly StackPanel sessionHost = new();
    private readonly DateTime startDate;
    private readonly DateTime endDate;
    private readonly HashSet<string> dayKeys = new(StringComparer.Ordinal);
    private List<(LocalUsageSession Session, LocalUsageDay Day)> daySessions = new();
    private readonly Dictionary<string, List<LocalUsageSession>> families = new();
    private int shownSessions;

    private bool IsMultiDay => this.endDate > this.startDate;

    public UsageDetailPanel(ProviderCatalogEntry entry, CostPayload cost, UsageStore store, Palette palette, DateTime? start, DateTime? end, double maxHeight)
    {
        this.entry = entry;
        this.cost = cost;
        this.store = store;
        this.palette = palette;
        this.barColor = CardModelBuilder.BrandColor(entry);
        this.currency = cost.CurrencyCode ?? "USD";
        var s = (start ?? this.LatestDayWithUsage()).Date;
        var e = (end ?? s).Date;
        (this.startDate, this.endDate) = s <= e ? (s, e) : (e, s);
        for (var d = this.startDate; d <= this.endDate; d = d.AddDays(1))
        {
            this.dayKeys.Add(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        var root = new StackPanel { Width = PanelWidth - 32, Margin = new Thickness(16, 12, 16, 12) };
        this.Child = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = maxHeight,
            Content = root,
            Focusable = false,
        };

        root.Children.Add(this.dayHost);
        if (UsageStore.HasSessionHistory(entry.Provider))
        {
            var divider = MenuElements.Divider(palette);
            divider.Margin = new Thickness(0, 14, 0, 10);
            root.Children.Add(divider);
            root.Children.Add(this.sessionHost);
        }

        var disclaimer = MenuElements.Text(L("Estimated from local logs · may differ from your bill"), Typography.Caption - 1, palette.Tertiary, wrapping: TextWrapping.Wrap);
        disclaimer.Margin = new Thickness(0, 12, 0, 0);
        root.Children.Add(disclaimer);

        this.RenderDay();
        this.RenderSessions();
        if (UsageStore.HasSessionHistory(entry.Provider))
        {
            this.LoadSessions();
        }
    }

    private async void LoadSessions()
    {
        var previous = this.store.LocalUsageFor(this.entry.Provider);
        var snapshot = await this.store.LoadLocalUsageAsync(this.entry.Provider);
        if (!ReferenceEquals(snapshot, previous) || snapshot == null)
        {
            this.RenderDay();
            this.RenderSessions();
        }
    }

    private static DateTime? ParseDay(string? value) =>
        value != null && DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.Date
            : null;

    private DateTime LatestDayWithUsage() =>
        this.cost.Daily
            .Where(day => day.TotalCost.HasValue || day.TotalTokens.HasValue)
            .Select(day => ParseDay(day.Date))
            .Where(date => date.HasValue)
            .Select(date => date!.Value)
            .DefaultIfEmpty(DateTime.Today)
            .Max();

    private sealed record DayPoint(DateTime Date, long Tokens, double? Cost);

    private sealed record DayUsage(
        double? Cost,
        long? Tokens,
        int Incomplete,
        List<(string Model, double? Cost, long? Tokens)> Models,
        List<LocalUsageHour>? Hours = null,
        List<DayPoint>? DailyPoints = null,
        bool Estimated = false);

    /// Reads the history for the selected single day or multi-day range.
    private DayUsage RangeData()
    {
        if (this.store.LocalUsageFor(this.entry.Provider) is { } snapshot)
        {
            var matchedDays = snapshot.Daily.Where(day => this.dayKeys.Contains(day.Day)).ToList();
            if (matchedDays.Count == 0)
            {
                return new DayUsage(null, null, 0, new List<(string, double?, long?)>());
            }
            var models = snapshot.Sessions
                .SelectMany(session => session.Daily.Where(day => this.dayKeys.Contains(day.Day)))
                .SelectMany(day => day.Models)
                .GroupBy(model => model.Model)
                .Select(group => (
                    Model: group.Key,
                    Cost: group.Any(model => model.EstimatedCostUSD.HasValue) ? group.Sum(model => model.EstimatedCostUSD ?? 0) : (double?)null,
                    Tokens: (long?)group.Sum(model => model.TotalTokens)))
                .OrderByDescending(model => model.Cost ?? 0)
                .ThenByDescending(model => model.Tokens ?? 0)
                .ToList();
            var totalTokens = matchedDays.Sum(d => d.TotalTokens);
            double? totalCost = matchedDays.Any(d => d.EstimatedCostUSD.HasValue)
                ? matchedDays.Sum(d => d.EstimatedCostUSD ?? 0)
                : null;
            var estimated = matchedDays.Any(d => d.Estimated);
            if (!this.IsMultiDay)
            {
                return new DayUsage(totalCost, totalTokens, 0, models, matchedDays[0].Hours, null, estimated);
            }
            var byDay = matchedDays.ToDictionary(d => d.Day, StringComparer.Ordinal);
            var points = new List<DayPoint>();
            for (var d = this.startDate; d <= this.endDate; d = d.AddDays(1))
            {
                var k = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                points.Add(byDay.TryGetValue(k, out var m)
                    ? new DayPoint(d, m.TotalTokens, m.EstimatedCostUSD)
                    : new DayPoint(d, 0, null));
            }
            return new DayUsage(totalCost, totalTokens, 0, models, null, points, estimated);
        }

        var reportedDays = this.cost.Daily
            .Where(day => this.dayKeys.Contains(day.Date) && (day.TotalCost.HasValue || day.TotalTokens.HasValue))
            .ToList();
        if (reportedDays.Count == 0)
        {
            return new DayUsage(null, null, 0, new List<(string, double?, long?)>());
        }
        var repModels = reportedDays
            .SelectMany(d => d.ModelBreakdowns ?? new List<CostModelBreakdown>())
            .GroupBy(m => m.ModelName)
            .Select(g => (
                Model: g.Key,
                Cost: g.Any(m => m.Cost.HasValue) ? g.Sum(m => m.Cost ?? 0) : (double?)null,
                Tokens: g.Any(m => m.TotalTokens.HasValue) ? (long?)g.Sum(m => m.TotalTokens ?? 0) : null))
            .OrderByDescending(m => m.Cost ?? 0)
            .ThenByDescending(m => m.Tokens ?? 0)
            .ToList();
        var repTokens = reportedDays.Sum(d => d.TotalTokens ?? 0);
        double? repCost = reportedDays.Any(d => d.TotalCost.HasValue) ? reportedDays.Sum(d => d.TotalCost ?? 0) : null;
        var repInc = reportedDays.Sum(d => d.IncompleteRequestCount ?? 0);
        List<DayPoint>? repPoints = null;
        if (this.IsMultiDay)
        {
            var byDay = reportedDays.ToDictionary(d => d.Date, StringComparer.Ordinal);
            repPoints = new List<DayPoint>();
            for (var d = this.startDate; d <= this.endDate; d = d.AddDays(1))
            {
                var k = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                repPoints.Add(byDay.TryGetValue(k, out var m)
                    ? new DayPoint(d, m.TotalTokens ?? 0, m.TotalCost)
                    : new DayPoint(d, 0, null));
            }
        }
        return new DayUsage(repCost, repTokens, repInc, repModels, null, repPoints);
    }

    // MARK: - Day

    private void RenderDay()
    {
        this.dayHost.Children.Clear();
        var day = this.RangeData();
        var title = this.IsMultiDay
            ? $"{DotDate(this.startDate)} – {(this.endDate.Year == this.startDate.Year ? $"{this.endDate.Month}.{this.endDate.Day}" : DotDate(this.endDate))} · {(int)(this.endDate - this.startDate).TotalDays + 1}d"
            : DotDate(this.startDate);
        this.dayHost.Children.Add(MenuElements.Text(title, Typography.Body, this.palette.Primary, FontWeights.SemiBold));
        var summary = day.Cost == null && day.Tokens == null
            ? L("windows_no_day_usage")
            : this.AmountLine(day.Cost, day.Tokens ?? 0) + UsageFormatter.IncompleteUsageSuffix(day.Incomplete)
                + (day.Estimated ? $" · {L("windows_estimated")}" : "");
        var summaryBlock = MenuElements.Text(summary, Typography.Caption, this.palette.Secondary);
        summaryBlock.Margin = new Thickness(0, 3, 0, 4);
        this.dayHost.Children.Add(summaryBlock);
        if (!this.IsMultiDay && day.Hours is { Count: > 0 } hours && hours.Any(h => h.Tokens > 0))
        {
            this.dayHost.Children.Add(this.BuildHourlyChart(hours));
        }
        else if (this.IsMultiDay && day.DailyPoints is { Count: > 1 } points && points.Any(p => p.Tokens > 0))
        {
            this.dayHost.Children.Add(this.BuildMultiDayChart(points));
        }
        foreach (var model in day.Models)
        {
            this.dayHost.Children.Add(this.ValueRow(CostHistoryView.ModelDisplayName(model.Model), model.Tokens, model.Cost));
        }
    }

    /// Borderless multi-day token bar chart for dragged date ranges, with live hover detail.
    private FrameworkElement BuildMultiDayChart(List<DayPoint> points)
    {
        var maxTokens = points.Max(p => p.Tokens);
        var peak = points.OrderByDescending(p => p.Tokens).First();

        var container = new StackPanel { Margin = new Thickness(0, 8, 0, 6) };
        var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.Children.Add(MenuElements.Text(L("windows_daily_tokens"), Typography.Caption - 1, this.palette.Secondary));

        string DefaultDetail() =>
            $"{L("windows_hourly_peak")} {peak.Date.Month}.{peak.Date.Day} · {UsageFormatter.TokenCountString(peak.Tokens)}";

        var detail = MenuElements.Text(DefaultDetail(), Typography.Caption - 1, this.palette.Secondary);
        detail.HorizontalAlignment = HorizontalAlignment.Right;
        detail.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(detail, 1);
        header.Children.Add(detail);
        container.Children.Add(header);

        const double chartHeight = 56;
        var barNormal = Color.FromArgb(0xCC, this.barColor.R, this.barColor.G, this.barColor.B);
        var barHover = this.barColor;
        var emptyBar = this.palette.IsDark
            ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x14, 0x00, 0x00, 0x00);
        var columnHoverBg = this.palette.IsDark
            ? Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x10, 0x00, 0x00, 0x00);

        var barsGrid = new UniformGrid { Rows = 1, Columns = points.Count, Height = chartHeight, Margin = new Thickness(0, 2, 0, 0) };
        double gap = points.Count <= 10 ? 3 : points.Count <= 20 ? 1.5 : 0.8;
        foreach (var pt in points)
        {
            var point = pt;
            double ratio = maxTokens > 0 ? (double)point.Tokens / maxTokens : 0;
            double barH = point.Tokens > 0 ? Math.Max(3.5, Math.Round(ratio * (chartHeight - 4))) : 2;
            var bar = new Border
            {
                Height = barH,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(gap, 0, gap, 0),
                CornerRadius = new CornerRadius(2, 2, 0.5, 0.5),
                Background = Palette.Brush(point.Tokens > 0 ? barNormal : emptyBar),
            };
            var slot = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(3),
                Cursor = Cursors.Hand,
                Child = bar,
            };
            slot.MouseEnter += (_, _) =>
            {
                slot.Background = Palette.Brush(columnHoverBg);
                if (point.Tokens > 0)
                {
                    bar.Background = Palette.Brush(barHover);
                    detail.Text = $"{point.Date.Month}.{point.Date.Day} · {this.AmountLine(point.Cost, point.Tokens)}";
                }
                else
                {
                    detail.Text = $"{point.Date.Month}.{point.Date.Day} · 0 token";
                }
                detail.Foreground = Palette.Brush(this.palette.Primary);
            };
            slot.MouseLeave += (_, _) =>
            {
                slot.Background = Brushes.Transparent;
                bar.Background = Palette.Brush(point.Tokens > 0 ? barNormal : emptyBar);
                detail.Text = DefaultDetail();
                detail.Foreground = Palette.Brush(this.palette.Secondary);
            };
            barsGrid.Children.Add(slot);
        }
        container.Children.Add(barsGrid);

        var axis = new Grid { Margin = new Thickness(2, 3, 2, 0) };
        axis.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        axis.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var firstTick = MenuElements.Text($"{points[0].Date.Month}.{points[0].Date.Day}", Typography.Caption - 2, this.palette.Tertiary);
        var lastTick = MenuElements.Text($"{points[^1].Date.Month}.{points[^1].Date.Day}", Typography.Caption - 2, this.palette.Tertiary);
        Grid.SetColumn(lastTick, 1);
        axis.Children.Add(firstTick);
        axis.Children.Add(lastTick);
        container.Children.Add(axis);

        return container;
    }

    /// 24-hour token bar chart between the day's total and per-model breakdown, with live hover detail.
    private FrameworkElement BuildHourlyChart(List<LocalUsageHour> hours)
    {
        var byHour = new (long Tokens, double? Cost)[24];
        foreach (var h in hours)
        {
            if (h.Hour is >= 0 and < 24)
            {
                byHour[h.Hour] = (h.Tokens, h.EstimatedCostUSD);
            }
        }
        long maxTokens = 0;
        int peakHour = 0;
        for (int i = 0; i < 24; i++)
        {
            if (byHour[i].Tokens > maxTokens)
            {
                maxTokens = byHour[i].Tokens;
                peakHour = i;
            }
        }

        var container = new StackPanel { Margin = new Thickness(0, 8, 0, 6) };

        var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.Children.Add(MenuElements.Text(L("windows_hourly_usage"), Typography.Caption - 1, this.palette.Secondary));

        string DefaultDetail() =>
            $"{L("windows_hourly_peak")} {peakHour:00}:00 · {UsageFormatter.TokenCountString(maxTokens)}";

        var detail = MenuElements.Text(DefaultDetail(), Typography.Caption - 1, this.palette.Secondary);
        detail.HorizontalAlignment = HorizontalAlignment.Right;
        detail.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(detail, 1);
        header.Children.Add(detail);
        container.Children.Add(header);

        const double chartHeight = 56;
        var barNormal = Color.FromArgb(0xCC, this.barColor.R, this.barColor.G, this.barColor.B);
        var barHover = this.barColor;
        var emptyBar = this.palette.IsDark
            ? Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x14, 0x00, 0x00, 0x00);
        var columnHoverBg = this.palette.IsDark
            ? Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x10, 0x00, 0x00, 0x00);

        var barsGrid = new UniformGrid { Rows = 1, Columns = 24, Height = chartHeight };
        for (int hour = 0; hour < 24; hour++)
        {
            var h = hour;
            var (tokens, costUsd) = byHour[h];
            double ratio = maxTokens > 0 ? (double)tokens / maxTokens : 0;
            double barH = tokens > 0 ? Math.Max(3.5, Math.Round(ratio * (chartHeight - 4))) : 2;

            var bar = new Border
            {
                Height = barH,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(1.5, 0, 1.5, 0),
                CornerRadius = new CornerRadius(2, 2, 0.5, 0.5),
                Background = Palette.Brush(tokens > 0 ? barNormal : emptyBar),
            };

            var slot = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(3),
                Cursor = Cursors.Hand,
                Child = bar,
            };

            slot.MouseEnter += (_, _) =>
            {
                slot.Background = Palette.Brush(columnHoverBg);
                if (tokens > 0)
                {
                    bar.Background = Palette.Brush(barHover);
                    detail.Text = $"{h:00}:00–{(h + 1) % 24:00}:00 · {this.AmountLine(costUsd, tokens)}";
                }
                else
                {
                    detail.Text = $"{h:00}:00–{(h + 1) % 24:00}:00 · 0 token";
                }
                detail.Foreground = Palette.Brush(this.palette.Primary);
            };
            slot.MouseLeave += (_, _) =>
            {
                slot.Background = Brushes.Transparent;
                bar.Background = Palette.Brush(tokens > 0 ? barNormal : emptyBar);
                detail.Text = DefaultDetail();
                detail.Foreground = Palette.Brush(this.palette.Secondary);
            };
            barsGrid.Children.Add(slot);
        }

        barsGrid.Margin = new Thickness(0, 2, 0, 0);
        container.Children.Add(barsGrid);

        var axis = new Grid { Margin = new Thickness(2, 3, 2, 0) };
        for (int i = 0; i < 4; i++)
        {
            axis.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        axis.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string[] ticks = { "00", "06", "12", "18", "24" };
        for (int i = 0; i < ticks.Length; i++)
        {
            var tick = MenuElements.Text(ticks[i], Typography.Caption - 2, this.palette.Tertiary);
            if (i == ticks.Length - 1)
            {
                tick.HorizontalAlignment = HorizontalAlignment.Right;
            }
            Grid.SetColumn(tick, i);
            axis.Children.Add(tick);
        }
        container.Children.Add(axis);

        return container;
    }

    /// Bold name on the left, "tokens · amount" on the right with the amount in the lighter color.
    private FrameworkElement ValueRow(string title, long? tokens, double? cost, string? detail = null, bool showsBar = true, bool boldTitle = true, bool? indent = null, bool estimated = false)
    {
        var row = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(indent ?? showsBar ? 10 : 0) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (showsBar)
        {
            row.Children.Add(new Border { Width = 2, Background = Palette.Brush(this.barColor), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 1, 0, 1) });
        }
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(MenuElements.Text(title, Typography.Caption, this.palette.Primary, boldTitle ? FontWeights.SemiBold : null));
        if (detail != null)
        {
            texts.Children.Add(MenuElements.Text(detail, Typography.Caption - 1, this.palette.Tertiary));
        }
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);
        var amount = this.TokensThenCost(tokens, cost, estimated: estimated);
        amount.Margin = new Thickness(8, 0, 0, 0);
        amount.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(amount, 2);
        row.Children.Add(amount);
        return row;
    }

    /// "15M token · $1.94 · cache rate 98%": tokens in the primary color, the rest lighter.
    private TextBlock TokensThenCost(long? tokens, double? cost, string? trailing = null, bool estimated = false)
    {
        var text = new TextBlock { FontFamily = Typography.Family, FontSize = Typography.Caption };
        if (tokens is { } count)
        {
            text.Inlines.Add(new System.Windows.Documents.Run(L("windows_tokens", UsageFormatter.TokenCountString(count)) + " · ")
            {
                Foreground = Palette.Brush(this.palette.Primary),
            });
        }
        var rest = cost is { } value ? this.Money(value) : L(estimated ? "windows_estimated" : "windows_cost_not_counted");
        text.Inlines.Add(new System.Windows.Documents.Run(trailing == null ? rest : $"{rest} · {trailing}")
        {
            Foreground = Palette.Brush(this.palette.Secondary),
        });
        return text;
    }

    // MARK: - Sessions

    private void RenderSessions()
    {
        if (!UsageStore.HasSessionHistory(this.entry.Provider))
        {
            return;
        }
        this.sessionHost.Children.Clear();
        var date = this.endDate;
        var snapshot = this.store.LocalUsageFor(this.entry.Provider);
        this.daySessions = snapshot == null
            ? new List<(LocalUsageSession, LocalUsageDay)>()
            : this.GroupedRangeSessions(snapshot)
                .OrderByDescending(item => item.Day.EstimatedCostUSD ?? 0)
                .ThenByDescending(item => item.Day.TotalTokens)
                .ToList();

        var header = MenuElements.Text(L("windows_day_sessions", this.daySessions.Count), Typography.Body, this.palette.Primary, FontWeights.SemiBold);
        header.Margin = new Thickness(0, 0, 0, 8);
        this.sessionHost.Children.Add(header);
        if (snapshot == null)
        {
            var text = this.store.IsLoadingLocalUsage(this.entry.Provider) ? L("windows_loading_sessions") : L("windows_sessions_unavailable");
            this.sessionHost.Children.Add(MenuElements.Text(text, Typography.Caption, this.palette.Secondary));
            return;
        }
        if (this.daySessions.Count == 0)
        {
            this.sessionHost.Children.Add(MenuElements.Text(L("windows_no_day_sessions"), Typography.Caption, this.palette.Secondary));
        }
        var list = new StackPanel();
        this.sessionHost.Children.Add(list);
        this.shownSessions = 0;
        var more = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderBrush = Palette.Brush(this.palette.Separator),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 2, 0, 0),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
        };
        var moreText = MenuElements.Text("", Typography.Caption, this.palette.Primary);
        moreText.HorizontalAlignment = HorizontalAlignment.Center;
        more.Child = moreText;
        more.MouseEnter += (_, _) => more.Background = Palette.Brush(this.palette.Fill);
        more.MouseLeave += (_, _) => more.Background = Brushes.Transparent;
        void ShowPage()
        {
            var end = Math.Min(this.shownSessions + SessionPageSize, this.daySessions.Count);
            for (; this.shownSessions < end; this.shownSessions++)
            {
                var (session, daily) = this.daySessions[this.shownSessions];
                list.Children.Add(this.SessionCard(session, daily, date));
            }
            var remaining = this.daySessions.Count - this.shownSessions;
            moreText.Text = L("windows_load_more_sessions", remaining);
            more.Visibility = remaining > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        more.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            ShowPage();
        };
        this.sessionHost.Children.Add(more);
        ShowPage();

        if (this.RangeData().Tokens is { } dayTokens)
        {
            var attributed = this.daySessions.Sum(item => item.Day.TotalTokens);
            var missing = dayTokens - attributed;
            if (missing > Math.Max(10_000, dayTokens * 0.02))
            {
                var notice = MenuElements.Text(L("windows_unattributed_tokens", UsageFormatter.TokenCountString(missing)), Typography.Caption - 1, this.palette.Tertiary, wrapping: TextWrapping.Wrap);
                notice.Margin = new Thickness(0, 6, 0, 0);
                this.sessionHost.Children.Add(notice);
            }
        }
    }

    /// One entry per top-level session: subagent threads are folded into the session that spawned them, and
    /// subagents whose parent is outside the index are left to the unattributed note.
    private IEnumerable<(LocalUsageSession Session, LocalUsageDay Day)> GroupedRangeSessions(LocalUsageSnapshot snapshot)
    {
        var byId = snapshot.Sessions.GroupBy(session => session.Id).ToDictionary(group => group.Key, group => group.First());
        string? Root(LocalUsageSession session)
        {
            var current = session;
            for (var depth = 0; current.ParentSessionId is { } parent && depth < 16; depth++)
            {
                if (!byId.TryGetValue(parent, out var next))
                {
                    return null;
                }
                current = next;
            }
            return current.ParentSessionId == null ? current.Id : null;
        }

        this.families.Clear();
        foreach (var session in snapshot.Sessions)
        {
            if (Root(session) is { } owner)
            {
                if (!this.families.TryGetValue(owner, out var members))
                {
                    this.families[owner] = members = new List<LocalUsageSession>();
                }
                members.Add(session);
            }
        }

        var grouped = new Dictionary<string, List<LocalUsageDay>>();
        foreach (var session in snapshot.Sessions)
        {
            if (Root(session) is not { } root)
            {
                continue;
            }
            foreach (var daily in session.Daily.Where(point => this.dayKeys.Contains(point.Day) && (point.TotalTokens > 0 || point.EstimatedCostUSD > 0)))
            {
                if (!grouped.TryGetValue(root, out var days))
                {
                    grouped[root] = days = new List<LocalUsageDay>();
                }
                days.Add(daily);
            }
        }
        var labelKey = this.endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return grouped.Select(pair => (byId[pair.Key], pair.Value.Count == 1 ? pair.Value[0] : MergeDays(labelKey, pair.Value)));
    }

    private static LocalUsageDay MergeDays(string dayKey, List<LocalUsageDay> days)
    {
        var models = days
            .SelectMany(day => day.Models)
            .GroupBy(model => model.Model)
            .Select(group => new LocalUsageDayModel
            {
                Model = group.Key,
                TotalTokens = group.Sum(model => model.TotalTokens),
                InputTokens = group.All(model => model.InputTokens.HasValue) ? group.Sum(model => model.InputTokens!.Value) : null,
                CachedInputTokens = group.Sum(model => model.CachedInputTokens),
                EstimatedCostUSD = group.Any(model => model.EstimatedCostUSD.HasValue) ? group.Sum(model => model.EstimatedCostUSD ?? 0) : null,
            })
            .OrderByDescending(model => model.EstimatedCostUSD ?? 0)
            .ThenByDescending(model => model.TotalTokens)
            .ToList();
        return new LocalUsageDay
        {
            Day = dayKey,
            TotalTokens = days.Sum(day => day.TotalTokens),
            CachedInputTokens = days.Sum(day => day.CachedInputTokens ?? 0),
            EstimatedCostUSD = days.Any(day => day.EstimatedCostUSD.HasValue) ? days.Sum(day => day.EstimatedCostUSD ?? 0) : null,
            Models = models,
            Estimated = days.Any(day => day.Estimated),
        };
    }

    private FrameworkElement SessionCard(LocalUsageSession session, LocalUsageDay daily, DateTime day)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderBrush = Palette.Brush(this.palette.Separator),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
        };
        var content = new StackPanel();
        card.Child = content;

        var title = CleanTitle(session.DisplayTitle);
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleBlock = MenuElements.Text(title, Typography.Caption + 0.5, this.palette.Primary);
        titleBlock.ToolTip = title;
        top.Children.Add(titleBlock);
        if (session.LatestActivity is { } latest)
        {
            var local = latest.ToLocalTime().DateTime;
            var timeText = local.Date == day.Date
                ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
                : $"{local.Month}.{local.Day} {local.ToString("HH:mm", CultureInfo.InvariantCulture)}";
            var time = MenuElements.Text(timeText, Typography.Caption - 1, this.palette.Tertiary);
            time.Margin = new Thickness(8, 1, 0, 0);
            Grid.SetColumn(time, 1);
            top.Children.Add(time);
        }
        content.Children.Add(top);

        // "15M token · $1.94" on one line, the expand chevron on the right.
        var bottom = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var inputTokens = daily.Models.Count > 0 && daily.Models.All(model => model.InputTokens.HasValue)
            ? daily.Models.Sum(model => model.InputTokens!.Value)
            : (long?)null;
        bottom.Children.Add(this.TokensThenCost(daily.TotalTokens, daily.EstimatedCostUSD,
            CacheRateText(daily.CachedInputTokens ?? 0, inputTokens, daily.TotalTokens), daily.Estimated));
        var chevron = new TextBlock
        {
            Text = "\uE76C",
            FontFamily = Typography.Symbols,
            FontSize = 9,
            Foreground = Palette.Brush(this.palette.Tertiary),
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(0),
        };
        Grid.SetColumn(chevron, 1);
        bottom.Children.Add(chevron);
        content.Children.Add(bottom);

        StackPanel? details = null;
        card.MouseEnter += (_, _) => card.Background = Palette.Brush(this.palette.Fill);
        card.MouseLeave += (_, _) => card.Background = Brushes.Transparent;
        card.MouseLeftButtonUp += (_, args) =>
        {
            args.Handled = true;
            if (details == null)
            {
                details = this.SessionHistory(session, day);
                content.Children.Add(details);
            }
            else
            {
                details.Visibility = details.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            }
            chevron.RenderTransform = new RotateTransform(details.Visibility == Visibility.Visible ? 90 : 0);
        };
        return card;
    }

    /// The whole session (subagents included), then every day it used, newest first, with that day's models.
    /// The brand bar marks the day picked in the grid.
    private StackPanel SessionHistory(LocalUsageSession session, DateTime selectedDay)
    {
        var details = new StackPanel { Margin = new Thickness(0, 7, 0, 0) };
        var divider = MenuElements.Divider(this.palette);
        divider.Margin = new Thickness(0, 0, 0, 2);
        details.Children.Add(divider);

        var family = this.families.GetValueOrDefault(session.Id) ?? new List<LocalUsageSession> { session };
        var allEstimated = family.All(member => member.Estimated);
        details.Children.Add(this.ValueRow(
            L("windows_session_total"),
            family.Sum(member => member.Totals?.TotalTokens ?? 0),
            allEstimated ? null : family.Sum(member => member.CostEstimate?.KnownUSD ?? 0),
            showsBar: false,
            boldTitle: false,
            estimated: allEstimated));

        var history = family
            .SelectMany(member => member.Daily)
            .Where(point => point.TotalTokens > 0 || point.EstimatedCostUSD > 0)
            .GroupBy(point => point.Day)
            .Select(group => group.Count() == 1 ? group.First() : MergeDays(group.Key, group.ToList()))
            .OrderByDescending(point => point.Day, StringComparer.Ordinal);
        foreach (var point in history)
        {
            var date = ParseDay(point.Day) ?? selectedDay;
            var models = point.Models.Count > 0 ? string.Join(" · ", point.Models.Select(model => CostHistoryView.ModelDisplayName(model.Model))) : null;
            details.Children.Add(this.ValueRow(
                DotDate(date),
                point.TotalTokens,
                point.EstimatedCostUSD,
                models,
                showsBar: date == selectedDay.Date,
                boldTitle: false,
                indent: true,
                estimated: point.Estimated));
        }
        return details;
    }

    /// "Cache rate 89%": the cached share of input tokens, or null without cached tokens.
    private static string? CacheRateText(long cachedTokens, long? inputTokens, long totalTokens)
    {
        var denominator = inputTokens is > 0 ? inputTokens.Value : totalTokens;
        if (cachedTokens <= 0 || denominator <= 0)
        {
            return null;
        }
        var rate = Math.Min(1, (double)cachedTokens / denominator);
        return L("windows_cache_rate", rate.ToString("0%", CultureInfo.InvariantCulture));
    }

    // MARK: - Formatting

    private string Money(double value) => UsageFormatter.CurrencyString(value, this.currency);

    /// "2026.12.6".
    private static string DotDate(DateTime date) => $"{date.Year}.{date.Month}.{date.Day}";

    private string AmountLine(double? cost, long tokens) =>
        $"{L("windows_tokens", UsageFormatter.TokenCountString(tokens))} · {(cost is { } value ? this.Money(value) : "—")}";

    /// Codex titles are the first user message, which may start with attachment boilerplate. Sessions without one
    /// get the indexer's "Dec 2, 2026 at 1:31 AM · model" fallback; the card already shows time and model.
    public static string CleanTitle(string raw)
    {
        var text = raw ?? "";
        if (Regex.IsMatch(text, @"^[A-Z][a-z]{2} \d{1,2}, \d{4} at \d{1,2}:\d{2}\s?[AP]M · \S+$"))
        {
            return L("windows_untitled_session");
        }
        const string requestMarker = "## My request:";
        var marker = text.IndexOf(requestMarker, StringComparison.Ordinal);
        if (marker >= 0)
        {
            text = text[(marker + requestMarker.Length)..];
        }
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }
            return Regex.Replace(trimmed, @"\s+", " ");
        }
        return L("windows_untitled_session");
    }
}

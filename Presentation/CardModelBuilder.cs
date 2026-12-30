using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Media;
using CodexBar.Windows.Data;
using static CodexBar.Windows.Localization;

namespace CodexBar.Windows.Presentation;

/// Builds the menu card from CLI payloads, following `UsageMenuCardView.Model` in the Mac app
/// (MenuCardView.swift, MenuCardView+ModelHelpers.swift, MenuCardView+Costs.swift).
public static class CardModelBuilder
{
    public sealed record Input(
        ProviderCatalogEntry Entry,
        ProviderPayload? Payload,
        CostPayload? Cost,
        string? Error,
        bool IsRefreshing,
        bool IsStale,
        bool IsRefreshingCost,
        AppSettings Settings,
        Color LabelColor,
        DateTimeOffset Now,
        IReadOnlyList<LocalUsageDay>? LocalDaily = null,
        string? SelectedDeepSeekKeyId = null,
        IReadOnlyList<CodexBar.Windows.Native.AccountStore.ProviderAccount>? ProviderAccounts = null,
        CodexBar.Windows.Native.AiHotResetClient.ResetEvent? ResetBanner = null);

    private const string AntigravityQuotaSummaryPrefix = "antigravity-quota-summary-";

    private static bool IsAntigravityQuotaSummary(string id) =>
        id.StartsWith(AntigravityQuotaSummaryPrefix, StringComparison.Ordinal);

    private static bool IsAntigravityClaudeLane(string? id, string? title) =>
        (id != null && (id.Contains("claude", StringComparison.OrdinalIgnoreCase) || id.Contains("3p", StringComparison.OrdinalIgnoreCase)))
        || (title != null && (title.Contains("claude", StringComparison.OrdinalIgnoreCase) || title.Contains("gpt", StringComparison.OrdinalIgnoreCase)));

    /// Port of `AntigravityQuotaFamilyVisibility.idleWindowIDs`: a family whose lanes all report known zero usage
    /// is hidden, unless every family is untouched.
    private static HashSet<string> AntigravityIdleWindowIds(IReadOnlyList<NamedRateWindow> extras)
    {
        var lanes = extras.Where(e => IsAntigravityQuotaSummary(e.Id)).ToList();
        var families = lanes.GroupBy(AntigravityFamilyKey).ToList();
        var idleFamilies = families
            .Where(family => family.All(lane => lane.UsageKnown && (lane.Window?.UsedPercent ?? 0) <= 0))
            .ToList();
        if (idleFamilies.Count == 0 || idleFamilies.Count >= families.Count)
        {
            return new HashSet<string>();
        }
        return idleFamilies.SelectMany(family => family.Select(lane => lane.Id)).ToHashSet();
    }

    private static string AntigravityFamilyKey(NamedRateWindow lane)
    {
        var id = lane.Id.ToLowerInvariant();
        var title = lane.Title.ToLowerInvariant();
        if (id.Contains("gemini"))
        {
            return "gemini";
        }
        if (id.Contains("3p") || id.Contains("third-party"))
        {
            return "claude-gpt";
        }
        if (title.Contains("gemini"))
        {
            return "gemini";
        }
        if (title.Contains("claude") || title.Contains("gpt"))
        {
            return "claude-gpt";
        }
        foreach (var suffix in new[] { " 5-hour", " weekly" })
        {
            if (title.EndsWith(suffix, StringComparison.Ordinal) && title.Length > suffix.Length)
            {
                return title[..^suffix.Length].Trim();
            }
        }
        return title;
    }

    private static string AntigravityLaneTitle(string title)
    {
        if (title.EndsWith(" 5-hour", StringComparison.Ordinal))
        {
            return $"{title[..^" 5-hour".Length]} {L("windows_quota_5h")}";
        }
        if (title.EndsWith(" weekly", StringComparison.Ordinal))
        {
            return $"{title[..^" weekly".Length]} {L("windows_quota_weekly")}";
        }
        return L(title);
    }

    public static CardModel Build(Input input)
    {
        var usage = input.Payload?.Usage;
        var labels = input.Payload?.RateWindowLabels;
        var settings = input.Settings;
        var showUsed = settings.UsageBarsShowUsed;
        var resetStyle = settings.ResetTimesShowAbsolute ? ResetTimeDisplayStyle.Absolute : ResetTimeDisplayStyle.Countdown;
        var sessionThresholds = settings.QuotaWarningMarkersVisible
            ? settings.EffectiveQuotaWarningThresholds(input.Entry.Provider, isWeekly: false)
            : new List<int>();
        var weeklyThresholds = settings.QuotaWarningMarkersVisible
            ? settings.EffectiveQuotaWarningThresholds(input.Entry.Provider, isWeekly: true)
            : new List<int>();

        var metrics = new List<MetricModel>();
        if (usage != null)
        {
            void Add(string id, string title, RateWindow? window, PacePayload? pace)
            {
                if (window == null)
                {
                    return;
                }
                if (id == "primary" && input.Entry.BalanceOnly && !string.IsNullOrWhiteSpace(window.ResetDescription))
                {
                    var text = window.ResetDescription!.Trim();
                    if (input.Entry.Provider is "deepseek" or "dsh")
                    {
                        text = LocalizeDeepSeekBalance(text);
                    }
                    metrics.Add(new MetricModel { Id = id, Title = title, StatusText = text });
                    return;
                }
                var isWeekly = id == "secondary"
                    || (window.WindowMinutes is >= 7200)
                    || id.Contains("weekly", StringComparison.OrdinalIgnoreCase)
                    || title.Contains("weekly", StringComparison.OrdinalIgnoreCase)
                    || title.Contains("每周", StringComparison.OrdinalIgnoreCase)
                    || title.Contains("每週", StringComparison.OrdinalIgnoreCase);
                var thresholds = isWeekly ? weeklyThresholds : sessionThresholds;
                metrics.Add(BuildMetric(id, title, window, pace, showUsed, resetStyle, settings.PaceVisible, thresholds, input.Now));
            }

            var extras = usage.ExtraRateWindows ?? new List<NamedRateWindow>();
            // `antigravityQuotaSummaryLanes`: quota-summary buckets replace the family representatives.
            var quotaSummary = input.Entry.Provider == "antigravity" && extras.Any(e => IsAntigravityQuotaSummary(e.Id));
            var hideAgyClaude = input.Entry.Provider == "antigravity" && !settings.ShowAntigravityClaudeQuota;
            if (quotaSummary)
            {
                foreach (var extra in extras)
                {
                    if (extra.Window == null || !extra.UsageKnown)
                    {
                        continue;
                    }
                    if (hideAgyClaude && IsAntigravityClaudeLane(extra.Id, extra.Title))
                    {
                        continue;
                    }
                    Add("extra-" + extra.Id, AntigravityLaneTitle(extra.Title), extra.Window, null);
                }
            }
            else
            {
                var effPrimary = usage.Primary;
                var effSecondary = usage.Secondary;
                if (effPrimary != null && effSecondary == null && effPrimary.WindowMinutes is >= 7200)
                {
                    effSecondary = effPrimary;
                    effPrimary = null;
                }
                Add("primary", L(labels?.Primary ?? input.Entry.SessionLabel), effPrimary, input.Payload?.Pace?.Primary);
                var secondaryTitle = L(labels?.Secondary ?? input.Entry.WeeklyLabel);
                if (!hideAgyClaude || !IsAntigravityClaudeLane(labels?.Secondary, secondaryTitle))
                {
                    Add("secondary", secondaryTitle, effSecondary, input.Payload?.Pace?.Secondary);
                }
                if (labels?.Tertiary != null || input.Entry.SupportsOpus)
                {
                    var tertiaryTitle = L(labels?.Tertiary ?? input.Entry.OpusLabel ?? "Sonnet");
                    if (!hideAgyClaude || !IsAntigravityClaudeLane(labels?.Tertiary, tertiaryTitle))
                    {
                        Add("tertiary", tertiaryTitle, usage.Tertiary, input.Payload?.Pace?.Tertiary);
                    }
                }
                foreach (var extra in extras)
                {
                    if (extra.Window == null || !extra.UsageKnown)
                    {
                        continue;
                    }
                    if (hideAgyClaude && IsAntigravityClaudeLane(extra.Id, extra.Title))
                    {
                        continue;
                    }
                    Add("extra-" + extra.Id, L(extra.Title), extra.Window, null);
                }
            }
        }

        var subtitle = Subtitle(input);
        var email = AccountEmail(usage);
        if (settings.HidePersonalInfo && email.Length > 0)
        {
            email = RedactEmail(email);
        }

        var credits = input.Payload?.Credits;
        string? creditsText = null;
        if (credits != null && input.Entry.SupportsCredits && settings.ShowOptionalCreditsAndExtraUsage)
        {
            creditsText = UsageFormatter.CreditsString(credits.Remaining);
        }

        var providerCost = ProviderCostSection(usage?.ProviderCost, creditsText != null, settings);
        var inlineDashboard = InlineDashboard(input);
        // The inline dashboard replaces the plain cost lines, as `costSummaryInlineEnabled` does on the Mac.
        var tokenUsage = inlineDashboard == null ? TokenUsageSection(input) : null;
        var detailRows = new List<(string, string)>();
        foreach (var section in usage?.Details ?? new List<ProviderDetailSection>())
        {
            foreach (var row in section.Rows)
            {
                var value = string.Join(" · ", new[] { row.Value, row.SecondaryValue }.Where(v => !string.IsNullOrWhiteSpace(v)));
                if (value.Length > 0)
                {
                    detailRows.Add((L(row.Label), value));
                }
            }
        }

        var resetCredits = input.Entry.Provider == "codex" ? LimitResetCredits(usage?.CodexResetCredits, resetStyle, input.Now) : null;
        string? placeholder = null;
        if (metrics.Count == 0 && creditsText == null && providerCost == null && resetCredits == null)
        {
            if (usage != null && !usage.HasRateLimitWindows && detailRows.Count == 0)
            {
                placeholder = L("Limits not available");
            }
            else if (usage == null)
            {
                placeholder = input.IsRefreshing ? null : L("No usage yet");
            }
        }

        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(input.Payload?.Diagnostic))
        {
            var diagnostic = input.Payload!.Diagnostic!.Trim();
            notes.Add(diagnostic.Contains("local quota server is not readable on Windows", StringComparison.Ordinal)
                ? L("windows_antigravity_offline_note")
                : diagnostic);
        }

        ResetBannerModel? resetBanner = null;
        if (input.ResetBanner is { } ev)
        {
            var phaseLabel = ev.Phase switch
            {
                "in_progress" => L("windows_reset_watch_phase_progress"),
                "confirmed" => L("windows_reset_watch_phase_confirmed"),
                _ => L("windows_reset_watch_phase_announced"),
            };
            var detail = !string.IsNullOrWhiteSpace(ev.EstimateLabel) ? ev.EstimateLabel : ev.PostText;
            var tipParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(ev.PostText)) tipParts.Add(ev.PostText!);
            if (!string.IsNullOrWhiteSpace(ev.EstimateReason)) tipParts.Add(ev.EstimateReason!);
            resetBanner = new ResetBannerModel
            {
                Phase = ev.Phase,
                PhaseLabel = phaseLabel,
                Title = ev.Title,
                Detail = detail,
                ToolTip = tipParts.Count > 0 ? string.Join("\n", tipParts) : ev.Title,
                Url = ev.BestUrl,
            };
        }

        return new CardModel
        {
            LimitResetCredits = resetCredits,
            ResetBanner = resetBanner,
            InlineDashboard = inlineDashboard,
            UsageNotes = notes,
            Provider = input.Entry.Provider,
            ProviderName = ProviderTitle(input),
            Email = email,
            SubtitleText = subtitle.Text,
            SubtitleStyle = subtitle.Style,
            PlanText = PlanText(input.Entry, usage),
            Metrics = metrics,
            DetailRows = detailRows,
            CreditsText = creditsText,
            ProviderCost = providerCost,
            TokenUsage = tokenUsage,
            Placeholder = placeholder,
            ProgressColor = input.Entry.ProgressUsesBrandColor ? BrandColor(input.Entry) : input.LabelColor,
            IsStale = input.IsStale,
        };
    }

    /// One entry per day from the earliest known day through today: the scoped Codex history when present,
    /// otherwise the provider's cost report.
    private static List<InlineDashboardModel.ActivityDay> ActivityDays(CostPayload cost, IReadOnlyList<LocalUsageDay>? local, DateTimeOffset now)
    {
        var byDay = new Dictionary<DateTime, (long Tokens, double? Cost, bool Estimated)>();
        static DateTime? Parse(string value) =>
            DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date.Date : null;
        if (local != null)
        {
            foreach (var day in local)
            {
                if (Parse(day.Day) is { } date)
                {
                    byDay[date] = (day.TotalTokens, day.EstimatedCostUSD, day.Estimated);
                }
            }
        }
        else
        {
            foreach (var day in cost.Daily)
            {
                if (Parse(day.Date) is { } date && (day.TotalTokens.HasValue || day.TotalCost.HasValue))
                {
                    byDay[date] = (day.TotalTokens ?? 0, day.TotalCost, false);
                }
            }
        }
        var today = now.ToLocalTime().Date;
        if (byDay.Count == 0)
        {
            return new List<InlineDashboardModel.ActivityDay>();
        }
        var days = new List<InlineDashboardModel.ActivityDay>();
        for (var date = byDay.Keys.Min(); date <= today; date = date.AddDays(1))
        {
            days.Add(byDay.TryGetValue(date, out var value)
                ? new InlineDashboardModel.ActivityDay(date, value.Tokens, value.Cost, value.Estimated)
                : new InlineDashboardModel.ActivityDay(date, 0, null));
        }
        return days;
    }

    /// Port of `LimitResetCreditsPresentation.make`: available, unexpired credits, soonest expiry first; at most four
    /// expiries in the summary, the rest folded into "+N".
    private static LimitResetCreditsModel? LimitResetCredits(CodexResetCreditsSnapshot? snapshot, ResetTimeDisplayStyle style, DateTimeOffset now)
    {
        if (snapshot == null)
        {
            return null;
        }
        var available = snapshot.Credits
            .Where(credit => credit.Status == "available" && (credit.ExpiresAt == null || credit.ExpiresAt > now))
            .OrderBy(credit => credit.ExpiresAt == null ? 1 : 0)
            .ThenBy(credit => credit.ExpiresAt)
            .ThenBy(credit => credit.Id, StringComparer.Ordinal)
            .ToList();
        if (available.Count == 0)
        {
            return null;
        }
        var items = available.Select(credit =>
        {
            if (credit.ExpiresAt is not { } expires)
            {
                return (Full: L("No expiry"), Compact: L("No expiry"));
            }
            var formatted = style == ResetTimeDisplayStyle.Countdown
                ? UsageFormatter.CompactCountdown(expires, now)
                : UsageFormatter.ResetDescription(expires, now);
            return (Full: L("Expires %@", formatted), Compact: formatted);
        }).ToList();
        var visible = items.Take(4).Select(item => item.Compact).ToList();
        if (items.Count > visible.Count)
        {
            visible.Add($"+{items.Count - visible.Count}");
        }
        return new LimitResetCreditsModel
        {
            Text = available.Count == 1 ? L("1 available") : L("%d available", available.Count),
            ExpirySummary = string.Join(" · ", visible),
            HelpText = string.Join("\n", items.Select((item, index) => $"{index + 1}. {item.Full}")),
        };
    }

    public static Color BrandColor(ProviderCatalogEntry entry)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(entry.Color);
        }
        catch (FormatException)
        {
            return Colors.Gray;
        }
    }

    private static string ProviderTitle(Input input)
    {
        var version = input.Payload?.Version;
        if (string.IsNullOrWhiteSpace(version))
        {
            return input.Entry.DisplayName;
        }
        var match = System.Text.RegularExpressions.Regex.Match(version, @"[0-9]+(?:\.[0-9]+)*");
        return match.Success ? $"{input.Entry.DisplayName} {match.Value}" : input.Entry.DisplayName;
    }

    private static MetricModel BuildMetric(
        string id,
        string title,
        RateWindow window,
        PacePayload? pace,
        bool showUsed,
        ResetTimeDisplayStyle resetStyle,
        bool paceVisible,
        IReadOnlyList<int> thresholds,
        DateTimeOffset now)
    {
        var percent = Math.Clamp(showUsed ? window.UsedPercent : window.RemainingPercent, 0, 100);
        pace ??= ComputeWindowPace(window, id, title, now);
        string? left = null;
        string? right = null;
        double? pacePercent = null;
        var paceOnTop = true;
        if (paceVisible && pace != null && window.RemainingPercent > 0)
        {
            left = PaceLeftLabel(pace);
            right = PaceRightLabel(pace, window, now);
            var expected = showUsed ? pace.ExpectedUsedPercent : 100 - pace.ExpectedUsedPercent;
            pacePercent = pace.Stage == "onTrack" ? null : expected;
            paceOnTop = window.UsedPercent <= pace.ExpectedUsedPercent;
        }
        var markers = thresholds
            .Select(threshold => (double)(showUsed ? 100 - threshold : threshold))
            .Where(value => value > 0 && value < 100)
            .ToList();
        return new MetricModel
        {
            Id = id,
            Title = title,
            Percent = percent,
            ShowUsed = showUsed,
            ResetText = UsageFormatter.ResetLine(window, resetStyle, now),
            DetailLeftText = left,
            DetailRightText = right,
            PacePercent = pacePercent,
            PaceOnTop = paceOnTop,
            WarningMarkerPercents = markers,
        };
    }

    /// Mirrors `localizedDeepSeekBalanceDescription` (MenuCardView+ProviderDetailLocalization.swift).
    private static string LocalizeDeepSeekBalance(string description)
    {
        if (description == "Balance unavailable for API calls")
        {
            return L(description);
        }
        const string addCredits = " — add credits at ";
        var addIndex = description.IndexOf(addCredits, StringComparison.Ordinal);
        if (addIndex >= 0)
        {
            return L("%@ — add credits at %@", description[..addIndex], description[(addIndex + addCredits.Length)..]);
        }
        const string paidMarker = " (Paid: ";
        const string grantedMarker = " / Granted: ";
        var paidIndex = description.IndexOf(paidMarker, StringComparison.Ordinal);
        if (paidIndex >= 0 && description.EndsWith(')'))
        {
            var grantedIndex = description.IndexOf(grantedMarker, paidIndex + paidMarker.Length, StringComparison.Ordinal);
            if (grantedIndex >= 0)
            {
                var total = description[..paidIndex];
                var paid = description[(paidIndex + paidMarker.Length)..grantedIndex];
                var granted = description[(grantedIndex + grantedMarker.Length)..^1];
                return L("%@ (Paid: %@ / Granted: %@)", total, paid, granted);
            }
        }
        return description;
    }

    /// Computes pace (deficit/reserve + projected empty ETA) for any rate window with a reset timestamp.
    private static PacePayload? ComputeWindowPace(RateWindow window, string id, string title, DateTimeOffset now)
    {
        if (!window.ResetsAt.HasValue)
        {
            return null;
        }
        var windowMinutes = window.WindowMinutes ?? InferWindowMinutes(id, title);
        if (windowMinutes <= 0)
        {
            return null;
        }
        var durationSec = windowMinutes * 60.0;
        var remainingSec = (window.ResetsAt.Value - now).TotalSeconds;
        if (remainingSec <= 0 || remainingSec >= durationSec)
        {
            return null;
        }
        var elapsedSec = durationSec - remainingSec;
        var elapsedFraction = Math.Clamp(elapsedSec / durationSec, 0.0, 1.0);
        if (elapsedSec < 60 && window.UsedPercent <= 0)
        {
            return null;
        }
        if (elapsedSec < 60 && elapsedFraction < 0.005)
        {
            return null;
        }
        var expectedUsed = elapsedFraction * 100.0;
        var delta = window.UsedPercent - expectedUsed;
        var ratePerSec = elapsedSec > 0 ? window.UsedPercent / elapsedSec : 0;
        double? etaSec = ratePerSec > 0 ? Math.Max(0, (100.0 - window.UsedPercent) / ratePerSec) : null;
        var willLast = !etaSec.HasValue || etaSec.Value >= remainingSec;
        var stage = delta switch
        {
            <= -15 => "farBehind",
            <= -5 => "behind",
            < 5 => "onTrack",
            < 15 => "ahead",
            _ => "farAhead",
        };
        return new PacePayload
        {
            Stage = stage,
            DeltaPercent = delta,
            ExpectedUsedPercent = expectedUsed,
            WillLastToReset = willLast,
            EtaSeconds = etaSec,
        };
    }

    private static int InferWindowMinutes(string id, string title)
    {
        var combined = $"{id} {title}".ToLowerInvariant();
        if (combined.Contains("5-hour") || combined.Contains("5h") || combined.Contains("5 小时") || combined.Contains("5 小時"))
        {
            return 300;
        }
        if (combined.Contains("weekly") || combined.Contains("每周") || combined.Contains("每週") || combined.Contains("7d"))
        {
            return 10080;
        }
        if (combined.Contains("daily") || combined.Contains("每日") || combined.Contains("24h"))
        {
            return 1440;
        }
        return 0;
    }

    /// Port of `UsagePaceText.detailLeftLabel`.
    private static string PaceLeftLabel(PacePayload pace)
    {
        var delta = (int)Math.Round(Math.Abs(pace.DeltaPercent), MidpointRounding.AwayFromZero);
        if (delta == 0 || pace.Stage == "onTrack")
        {
            return L("On pace");
        }
        return pace.Stage is "slightlyAhead" or "ahead" or "farAhead"
            ? L("%d%% in deficit", delta)
            : L("%d%% in reserve", delta);
    }

    /// Port of `UsagePaceText.detailRightLabel`; the CLI summary carries the headroom hint.
    private static string? PaceRightLabel(PacePayload pace, RateWindow window, DateTimeOffset now)
    {
        if (pace.WillLastToReset)
        {
            var lasts = L("Lasts until reset");
            return pace.Summary.Contains("headroom", StringComparison.Ordinal)
                ? L("%@ · %@", lasts, L("1.5× headroom"))
                : lasts;
        }
        if (pace.EtaSeconds is not { } eta)
        {
            return null;
        }
        var countdown = UsageFormatter.ResetCountdownDescription(now.AddSeconds(eta), now);
        var text = countdown.StartsWith("in ", StringComparison.Ordinal) ? countdown[3..] : countdown;
        var isSession = window.WindowMinutes is { } minutes && minutes <= 1440;
        if (isSession)
        {
            return text == "now" ? L("Projected empty now") : L("Projected empty in %@", text);
        }
        return text == "now" ? L("Runs out now") : L("Runs out in %@", text);
    }

    private static (string Text, SubtitleStyle Style) Subtitle(Input input)
    {
        if (!string.IsNullOrWhiteSpace(input.Error))
        {
            return (input.Error.Trim(), SubtitleStyle.Error);
        }
        if (input.IsRefreshing)
        {
            return ($"{L("Refreshing")}…", SubtitleStyle.Loading);
        }
        if (input.Payload?.Usage?.UpdatedAt is { } updated && updated != default)
        {
            return (UsageFormatter.UpdatedString(updated, input.Now), SubtitleStyle.Info);
        }
        return (L("Not fetched yet"), SubtitleStyle.Info);
    }

    private static string AccountEmail(UsageSnapshot? usage)
    {
        var email = usage?.Identity?.AccountEmail ?? usage?.AccountEmail;
        return string.IsNullOrWhiteSpace(email) ? "" : email.Trim();
    }

    private static string? PlanText(ProviderCatalogEntry entry, UsageSnapshot? usage)
    {
        var plan = usage?.Identity?.LoginMethod ?? usage?.LoginMethod;
        if (string.IsNullOrWhiteSpace(plan))
        {
            return null;
        }
        if (entry.Provider == "codex")
        {
            plan = CodexPlanDisplayName(plan) ?? plan;
        }
        var cleaned = UsageFormatter.CleanPlanName(plan);
        return cleaned.Length == 0 ? plan : cleaned;
    }

    /// Mirrors `CodexPlanFormatting.displayName` for the plan identifiers Codex reports.
    private static string? CodexPlanDisplayName(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "free" => "Free",
        "plus" => "Plus",
        "prolite" or "pro_lite" or "pro-lite" or "pro100" or "pro_100" or "pro-100" => "Pro 100",
        "pro" or "pro200" or "pro_200" or "pro-200" => "Pro 200",
        "pro500" or "pro_500" or "pro-500" or "promax" or "pro_max" or "pro-max" => "Pro 500",
        "team" => "Team",
        "business" => "Business",
        "enterprise" => "Enterprise",
        "edu" => "Edu",
        _ => null,
    };

    public static string RedactEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 0)
        {
            return "••••";
        }
        return email[0] + "•••" + email[at..];
    }

    private static ProviderCostSectionModel? ProviderCostSection(
        ProviderCostSnapshot? cost,
        bool hasCreditsSection,
        AppSettings settings)
    {
        if (cost == null || !settings.ShowOptionalCreditsAndExtraUsage)
        {
            return null;
        }
        string Money(double value) => UsageFormatter.CurrencyString(value, cost.CurrencyCode);
        var periodLabel = LocalizedPeriod(cost.Period ?? "This month");

        if (string.Equals(cost.CurrencyCode, "Credits", StringComparison.OrdinalIgnoreCase))
        {
            if (cost.Limit <= 0)
            {
                if (hasCreditsSection || cost.Balance == null)
                {
                    return null;
                }
                return new ProviderCostSectionModel
                {
                    Title = L("Extra usage"),
                    SpendLine = $"{L("Balance")}: {UsageFormatter.CreditsNumberString(cost.Balance.Value)}",
                    InlineValue = true,
                };
            }
            var percent = Math.Clamp(cost.Used / cost.Limit * 100, 0, 100);
            return new ProviderCostSectionModel
            {
                Title = L("Extra usage"),
                PercentUsed = percent,
                SpendLine = $"{periodLabel}: {UsageFormatter.CreditsNumberString(cost.Used)} / {UsageFormatter.CreditsNumberString(cost.Limit)}",
                PercentLine = L("%.0f%% used", percent),
                BalanceLine = cost.Balance.HasValue ? $"{L("Balance")}: {UsageFormatter.CreditsNumberString(cost.Balance.Value)}" : null,
            };
        }

        if (cost.Limit <= 0)
        {
            if (cost.Balance is { } balance)
            {
                return new ProviderCostSectionModel
                {
                    Title = L("Credits"),
                    SpendLine = Money(balance),
                    InlineValue = true,
                };
            }
            if (cost.Used > 0)
            {
                return new ProviderCostSectionModel
                {
                    Title = L("API spend"),
                    SpendLine = $"{periodLabel}: {Money(cost.Used)}",
                };
            }
            return null;
        }

        var isQuota = cost.CurrencyCode == "Quota";
        var used = isQuota ? cost.Used.ToString("F0", CultureInfo.InvariantCulture) : Money(cost.Used);
        var limit = isQuota ? cost.Limit.ToString("F0", CultureInfo.InvariantCulture) : Money(cost.Limit);
        var percentUsed = Math.Clamp(cost.Used / cost.Limit * 100, 0, 100);
        return new ProviderCostSectionModel
        {
            Title = isQuota ? L("Quota usage") : L("Extra usage"),
            PercentUsed = percentUsed,
            SpendLine = $"{periodLabel}: {used} / {limit}",
            PercentLine = L("%.0f%% used", percentUsed),
            PersonalSpendLine = cost.PersonalUsed is > 0 ? $"{L("Your spend")}: {Money(cost.PersonalUsed.Value)}" : null,
        };
    }

    private static string LocalizedPeriod(string label) => label.Trim().ToLowerInvariant() switch
    {
        "last 30 days" => L("Last 30 days"),
        "this month" => L("This month"),
        "today" => L("Today"),
        "monthly" => L("Monthly"),
        _ => L(label.Trim()),
    };

    /// Port of `costHistoryInlineDashboard` (InlineUsageDashboardContent.swift).
    private static InlineDashboardModel? InlineDashboard(Input input)
    {
        if (!input.Settings.TokenCostUsageEnabled || !input.Entry.SupportsTokenCost ||
            input.Cost is not { } cost || (cost.Daily.Count == 0 && cost.MeteredCostUSD == null && cost.SessionTokens == null && cost.Last30DaysTokens == null))
        {
            return null;
        }
        var currency = cost.CurrencyCode ?? "USD";
        string Money(double value) => UsageFormatter.CurrencyString(value, currency);
        var historyDays = Math.Max(1, cost.HistoryDays ?? 30);
        var explicitLabel = cost.HistoryLabel != null ? L(cost.HistoryLabel) : null;
        var period = explicitLabel ?? (historyDays == 1 ? L("Today") : L("Last %d days", historyDays));
        var legacyMonth = explicitLabel == null && historyDays == 30;
        var historyTitle = explicitLabel ?? (legacyMonth ? L("30d cost") : historyDays == 1 ? L("Today") : $"{period} {L("Cost")}");
        var tokenHistoryTitle = legacyMonth ? L("30d tokens") : L("%@ tokens", period);

        var incomplete = cost.Daily.Sum(day => day.IncompleteRequestCount ?? 0);
        var historySuffix = UsageFormatter.IncompleteUsageSuffix(incomplete);
        var latest = cost.Daily.LastOrDefault(day => day.TotalCost.HasValue || day.TotalTokens.HasValue);

        var kpis = new List<InlineDashboardModel.Kpi>();
        if (input.Entry.Provider == "cursor" && cost.MeteredCostUSD is { } metered)
        {
            kpis.Add(new(L("Cursor-metered"), Money(metered), true));
        }
        if (input.LocalDaily is { } scoped)
        {
            // Local history filtered to the chosen scope: the same window as the cost report, from the scoped days.
            var today = input.Now.ToLocalTime().Date;
            var windowStart = today.AddDays(-(historyDays - 1));
            var inWindow = scoped
                .Select(day => (Date: DateTime.TryParseExact(day.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : DateTime.MinValue, Day: day))
                .Where(item => item.Date >= windowStart && item.Date <= today)
                .ToList();
            var todayDay = inWindow.FirstOrDefault(item => item.Date == today).Day;
            var windowCost = inWindow.Where(item => item.Day.EstimatedCostUSD.HasValue).Sum(item => item.Day.EstimatedCostUSD!.Value);
            var showZero = input.Entry.Provider is "deepseek" or "dsh";
            // Row 1: Today's tokens (emphasis) | 30d tokens
            kpis.Add(new(L("windows_today_tokens"), todayDay != null ? UsageFormatter.TokenCountString(todayDay.TotalTokens) : (showZero ? "0" : "—"), true));
            kpis.Add(new(tokenHistoryTitle, UsageFormatter.TokenCountString(inWindow.Sum(item => item.Day.TotalTokens)), false));
            // Row 2: Today's cost (emphasis) | 30d cost
            kpis.Add(new(L("windows_today_cost"), todayDay?.EstimatedCostUSD is { } todayCost ? Money(todayCost) : (showZero ? Money(0) : "—"), true));
            kpis.Add(new(historyTitle, inWindow.Any(item => item.Day.EstimatedCostUSD.HasValue) ? Money(windowCost) : (showZero ? Money(0) : "—"), false));
            // Row 3: This cycle (emphasis) | Last cycle
            AppendWeeklyCycleKpis(input, scoped.Select(d => (d.Day, d.TotalTokens, d.EstimatedCostUSD, d.Hours)), Money, kpis);
        }
        else
        {
            var showZero = input.Entry.Provider is "deepseek" or "dsh";
            // Row 1: Today's tokens (emphasis) | 30d tokens
            kpis.Add(new(L("windows_today_tokens"),
                cost.SessionTokens is { } todayTokens ? UsageFormatter.TokenCountString(todayTokens) : (showZero ? "0" : "—"), true));
            kpis.Add(new(tokenHistoryTitle,
                (cost.Last30DaysTokens is { } tokens ? UsageFormatter.TokenCountString(tokens) : (showZero ? "0" : "—")) + historySuffix, false));
            // Row 2: Today's cost (emphasis) | 30d cost
            kpis.Add(new(L("windows_today_cost"),
                cost.SessionCostUSD.HasValue ? Money(cost.SessionCostUSD.Value) : (showZero ? Money(0) : "—"), true));
            kpis.Add(new(historyTitle,
                (cost.Last30DaysCostUSD.HasValue ? Money(cost.Last30DaysCostUSD.Value) : (showZero ? Money(0) : "—")) + historySuffix, false));
            // Row 3: This cycle (emphasis) | Last cycle
            AppendWeeklyCycleKpis(input, cost.Daily.Select(d => (d.Date, d.TotalTokens ?? 0L, d.TotalCost, (List<LocalUsageHour>?)null)), Money, kpis);
        }

        var details = new List<string>();
        if (UsageFormatter.IncompleteUsageNote(incomplete) is { } note)
        {
            details.Add(note);
        }
        string? scope = null;
        IReadOnlyList<(string Key, string Label)>? scopeOptions = null;
        if (input.Entry.Provider == "deepseek")
        {
            var opts = new List<(string Key, string Label)>();
            var matchedAccIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var localAccounts = input.ProviderAccounts ?? Array.Empty<CodexBar.Windows.Native.AccountStore.ProviderAccount>();

            if (cost.KeyBreakdowns is { Count: > 0 } dsKeys)
            {
                foreach (var k in dsKeys)
                {
                    var label = k.KeyName;
                    if (!string.IsNullOrEmpty(k.SensitiveId))
                    {
                        var matchedAcc = localAccounts.FirstOrDefault(a =>
                            a.ApiKey is { Length: >= 4 } rk && k.SensitiveId.EndsWith(rk.Trim()[^4..], StringComparison.OrdinalIgnoreCase));
                        if (matchedAcc != null)
                        {
                            matchedAccIds.Add(matchedAcc.Id);
                            if (!string.IsNullOrWhiteSpace(matchedAcc.Label) && !string.Equals(matchedAcc.Label, "Default", StringComparison.OrdinalIgnoreCase))
                            {
                                label = matchedAcc.Label!;
                            }
                        }
                    }
                    var shortName = label.Length > 10 ? label[..9] + "…" : label;
                    opts.Add((k.KeyId, shortName));
                }
            }

            foreach (var acc in localAccounts)
            {
                if (matchedAccIds.Contains(acc.Id))
                {
                    continue;
                }
                var shortName = acc.ShortLabel.Length > 10 ? acc.ShortLabel[..9] + "…" : acc.ShortLabel;
                opts.Add(($"acc:{acc.Id}", shortName));
            }

            if (opts.Count > 0)
            {
                opts.Add(("all", L("windows_scope_all")));
                scope = string.IsNullOrWhiteSpace(input.SelectedDeepSeekKeyId) ? "all" : input.SelectedDeepSeekKeyId;
                scopeOptions = opts;
            }
        }
        else if (UsageStore.HasSessionHistory(input.Entry.Provider) && input.LocalDaily != null)
        {
            scope = input.Settings.CodexUsageScope;
        }
        return new InlineDashboardModel
        {
            Kpis = kpis,
            Activity = ActivityDays(cost, input.LocalDaily, input.Now),
            DetailLines = details,
            CurrencyCode = currency,
            Scope = scope,
            ScopeOptions = scopeOptions,
        };
    }

    private static void AppendWeeklyCycleKpis(
        Input input,
        IEnumerable<(string DayKey, long Tokens, double? Cost, List<LocalUsageHour>? Hours)> days,
        Func<double, string> money,
        List<InlineDashboardModel.Kpi> kpis)
    {
        if (input.Entry.Provider is not ("codex" or "antigravity"))
        {
            return;
        }
        if (input.Settings.CodexUsageScope == CodexHistoryScope.All)
        {
            return;
        }
        var (resetAt, currentUsedPct) = ResolveWeeklyWindow(input.Entry.Provider, input.Payload?.Usage);
        if (!resetAt.HasValue)
        {
            return;
        }

        // Hour-accurate weekly reset cycles:
        // Current cycle: [currentStart, cycleEndHour),
        // Previous cycle: [prevObservedStart, currentStart) — falls back to [currentStart - 7d, currentStart)
        // when no prior reset boundary has been observed yet.
        var resetLocal = resetAt.Value.ToLocalTime().DateTime;
        var cycleEndHour = new DateTime(resetLocal.Year, resetLocal.Month, resetLocal.Day, resetLocal.Hour, 0, 0);
        if (resetLocal.Minute >= 30)
        {
            cycleEndHour = cycleEndHour.AddHours(1);
        }
        var nominalStart = cycleEndHour.AddDays(-7);

        var accountKey = input.Payload?.Account ?? input.Payload?.Usage?.AccountEmail ?? input.Payload?.Usage?.Identity?.AccountEmail;
        var nominalStartOffset = new DateTimeOffset(nominalStart, TimeZoneInfo.Local.GetUtcOffset(nominalStart));
        var cycleEndOffset = new DateTimeOffset(cycleEndHour, TimeZoneInfo.Local.GetUtcOffset(cycleEndHour));
        var midCycleReset = CodexBar.Windows.Native.ResetHistoryStore.GetLatestCycleStartInWindow(
            input.Entry.Provider, accountKey, nominalStartOffset, cycleEndOffset);

        DateTime currentStart;
        DateTimeOffset currentStartOffset;
        if (midCycleReset.HasValue)
        {
            var mLocal = midCycleReset.Value.ToLocalTime().DateTime;
            currentStart = new DateTime(mLocal.Year, mLocal.Month, mLocal.Day, mLocal.Hour, 0, 0);
            currentStartOffset = midCycleReset.Value;
        }
        else
        {
            currentStart = nominalStart;
            currentStartOffset = nominalStartOffset;
        }

        var prevObserved = CodexBar.Windows.Native.ResetHistoryStore.GetPreviousCycleStart(
            input.Entry.Provider, accountKey, currentStartOffset);
        DateTime prevStart;
        if (prevObserved.HasValue)
        {
            var pLocal = prevObserved.Value.ToLocalTime().DateTime;
            prevStart = new DateTime(pLocal.Year, pLocal.Month, pLocal.Day, pLocal.Hour, 0, 0);
            if (pLocal.Minute >= 30)
            {
                prevStart = prevStart.AddHours(1);
            }
        }
        else
        {
            prevStart = cycleEndHour.AddDays(-14);
        }

        long curTokens = 0, prevTokens = 0;
        double curCost = 0, prevCost = 0;
        bool curHasCost = false, prevHasCost = false;

        foreach (var (dayKey, tokens, cost, hours) in days)
        {
            if (!DateTime.TryParseExact(dayKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                continue;
            }
            if (hours is { Count: > 0 })
            {
                foreach (var h in hours)
                {
                    var slot = date.AddHours(h.Hour);
                    if (slot >= currentStart && slot < cycleEndHour)
                    {
                        curTokens += h.Tokens;
                        if (h.EstimatedCostUSD.HasValue)
                        {
                            curCost += h.EstimatedCostUSD.Value;
                            curHasCost = true;
                        }
                    }
                    else if (slot >= prevStart && slot < currentStart)
                    {
                        prevTokens += h.Tokens;
                        if (h.EstimatedCostUSD.HasValue)
                        {
                            prevCost += h.EstimatedCostUSD.Value;
                            prevHasCost = true;
                        }
                    }
                }
            }
            else
            {
                // Fallback for legacy estimated days without hourly breakdown.
                var noon = date.AddHours(12);
                if (noon >= currentStart && noon < cycleEndHour)
                {
                    curTokens += tokens;
                    if (cost.HasValue)
                    {
                        curCost += cost.Value;
                        curHasCost = true;
                    }
                }
                else if (noon >= prevStart && noon < currentStart)
                {
                    prevTokens += tokens;
                    if (cost.HasValue)
                    {
                        prevCost += cost.Value;
                        prevHasCost = true;
                    }
                }
            }
        }

        string FormatCycleValue(long tokens, double cost, bool hasCost, double? usedPct)
        {
            if (tokens <= 0 && !hasCost)
            {
                return "—";
            }
            var parts = new List<string> { UsageFormatter.TokenCountString(tokens) };
            if (hasCost)
            {
                parts.Add(money(cost));
            }
            if (usedPct.HasValue)
            {
                var rounded = (int)Math.Round(Math.Clamp(usedPct.Value, 0, 100), MidpointRounding.AwayFromZero);
                parts.Add($"{rounded}%");
            }
            return string.Join(" · ", parts);
        }

        string RangeTag(DateTime start, DateTime end) => $"{start.Month}.{start.Day}–{end.Month}.{end.Day}";
        static string ExactRangeTip(DateTimeOffset start, DateTimeOffset end)
        {
            var s = start.ToLocalTime();
            var e = end.ToLocalTime();
            var sText = s.ToString("yyyy.M.d HH:mm", CultureInfo.InvariantCulture);
            var eText = s.Year == e.Year
                ? e.ToString("M.d HH:mm", CultureInfo.InvariantCulture)
                : e.ToString("yyyy.M.d HH:mm", CultureInfo.InvariantCulture);
            return $"{sText} – {eText}";
        }

        var exactEnd = resetAt.Value;
        var exactCurStart = midCycleReset ?? exactEnd.AddDays(-7);
        var exactPrevStart = prevObserved ?? exactCurStart.AddDays(-7);

        var prevUsedPct = prevObserved.HasValue
            ? CodexBar.Windows.Native.ResetHistoryStore.GetCycleMaxUsedPercent(input.Entry.Provider, accountKey, prevObserved.Value)
            : CodexBar.Windows.Native.ResetHistoryStore.GetCycleMaxUsedPercent(
                input.Entry.Provider, accountKey, new DateTimeOffset(prevStart, TimeZoneInfo.Local.GetUtcOffset(prevStart)));

        kpis.Add(new(
            $"{L("windows_cycle_current")} {RangeTag(currentStart, cycleEndHour)}",
            FormatCycleValue(curTokens, curCost, curHasCost, currentUsedPct),
            false,
            ExactRangeTip(exactCurStart, exactEnd)));
        kpis.Add(new(
            $"{L("windows_cycle_previous")} {RangeTag(prevStart, currentStart)}",
            FormatCycleValue(prevTokens, prevCost, prevHasCost, prevUsedPct),
            false,
            ExactRangeTip(exactPrevStart, exactCurStart)));
    }

    private static (DateTimeOffset? ResetsAt, double? UsedPercent) ResolveWeeklyWindow(string provider, UsageSnapshot? usage)
    {
        if (usage == null)
        {
            return (null, null);
        }
        if (provider == "codex")
        {
            return (usage.Secondary?.ResetsAt, usage.Secondary?.UsedPercent);
        }
        if (provider == "antigravity" && usage.ExtraRateWindows is { Count: > 0 } extras)
        {
            var geminiWeekly = extras.FirstOrDefault(e =>
                e.Window?.ResetsAt != null
                && e.Window.WindowMinutes is >= 7200
                && e.Title.Contains("gemini", StringComparison.OrdinalIgnoreCase));
            if (geminiWeekly?.Window is { ResetsAt: not null } gw)
            {
                return (gw.ResetsAt, gw.UsedPercent);
            }
            var anyWeekly = extras.FirstOrDefault(e => e.Window?.ResetsAt != null && e.Window.WindowMinutes is >= 7200);
            if (anyWeekly?.Window is { ResetsAt: not null } aw)
            {
                return (aw.ResetsAt, aw.UsedPercent);
            }
        }
        return (null, null);
    }

    /// Port of `UsageMenuCardView.Model.tokenUsageSection` (MenuCardView+Costs.swift).
    private static TokenUsageSectionModel? TokenUsageSection(Input input)
    {
        if (!input.Settings.TokenCostUsageEnabled || !input.Entry.SupportsTokenCost)
        {
            return null;
        }
        var snapshot = input.Cost;
        if (snapshot == null)
        {
            return input.IsRefreshingCost
                ? new TokenUsageSectionModel
                {
                    Header = L("Cost"),
                    IsRefreshing = true,
                    SessionLine = $"{L("Today")}: —",
                    MonthLine = $"{L("Last 30 days")}: —",
                }
                : null;
        }
        var currency = snapshot.CurrencyCode ?? "USD";
        var sessionCost = snapshot.SessionCostUSD.HasValue ? UsageFormatter.CurrencyString(snapshot.SessionCostUSD.Value, currency) : "—";
        var sessionLine = snapshot.SessionTokens.HasValue
            ? L("%@: %@ · %@ tokens", L("Today"), sessionCost, UsageFormatter.TokenCountString(snapshot.SessionTokens.Value))
            : $"{L("Today")}: {sessionCost}";

        var windowLabel = snapshot.HistoryLabel != null
            ? L(snapshot.HistoryLabel)
            : (snapshot.HistoryDays ?? 30) == 1 ? L("Today") : L("Last %d days", snapshot.HistoryDays ?? 30);
        var monthCost = snapshot.Last30DaysCostUSD.HasValue ? UsageFormatter.CurrencyString(snapshot.Last30DaysCostUSD.Value, currency) : "—";
        var monthTokens = snapshot.Last30DaysTokens ?? (snapshot.Daily.Sum(day => day.TotalTokens ?? 0) is var sum and > 0 ? sum : null);
        var monthLine = monthTokens.HasValue
            ? L("%@: %@ · %@ tokens", windowLabel, monthCost, UsageFormatter.TokenCountString(monthTokens.Value))
            : $"{windowLabel}: {monthCost}";
        string? metered = snapshot.MeteredCostUSD.HasValue
            ? L("Cursor-metered: %@ (%@)", UsageFormatter.CurrencyString(snapshot.MeteredCostUSD.Value, currency), windowLabel.ToLower(Culture))
            : null;
        var incomplete = snapshot.Daily.Sum(day => day.IncompleteRequestCount ?? 0);
        return new TokenUsageSectionModel
        {
            Header = L("Cost"),
            IsRefreshing = input.IsRefreshingCost,
            SessionLine = sessionLine,
            MonthLine = monthLine + UsageFormatter.IncompleteUsageSuffix(incomplete),
            MeteredLine = metered,
            HintLine = UsageFormatter.IncompleteUsageNote(incomplete),
            ErrorLine = snapshot.Error?.Message,
        };
    }
}

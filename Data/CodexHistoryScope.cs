using System.Collections.Generic;
using System.Linq;

namespace CodexBar.Windows.Data;

/// Filters a session history (Codex or Antigravity) to "current account" or "all" and reshapes it like the local
/// usage index, so the card and the details panel read one structure.
public static class CodexHistoryScope
{
    public const string Current = "current";
    public const string All = "all";

    /// The ChatGPT account that is signed in now. Codex only records `creator_account_id` on threads created after
    /// it started tracking accounts, so ChatGPT threads without one count as the current account; relays (custom
    /// providers) and threads tagged with another account only count under "all". Subagents follow the thread that
    /// spawned them.
    public static LocalUsageSnapshot Snapshot(CodexHistory history, string scope)
    {
        var byId = history.Sessions.GroupBy(session => session.Id).ToDictionary(group => group.Key, group => group.First());
        CodexHistorySession Root(CodexHistorySession session)
        {
            var current = session;
            for (var depth = 0; current.ParentSessionId is { } parent && depth < 16 && byId.TryGetValue(parent, out var next); depth++)
            {
                current = next;
            }
            return current;
        }
        bool DayIncluded(CodexHistorySession root, CodexHistoryDay day)
        {
            if (scope == All)
            {
                return true;
            }
            var firstParty = root.Provider is null or "openai" or "antigravity" or "deepseek" or "dsh";
            if (!firstParty)
            {
                return false;
            }
            var account = !string.IsNullOrWhiteSpace(day.AccountId) ? day.AccountId : root.AccountId;
            return string.IsNullOrWhiteSpace(account)
                || string.Equals(account, history.CurrentAccountId, System.StringComparison.OrdinalIgnoreCase);
        }

        var sessions = new List<LocalUsageSession>();
        var daily = new Dictionary<string, LocalUsageDay>();
        var dailyHours = new Dictionary<string, Dictionary<int, (long Tokens, double Cost, bool HasCost)>>();
        foreach (var session in history.Sessions)
        {
            var root = Root(session);
            var matchedDays = session.Days.Where(day => DayIncluded(root, day)).ToList();
            if (matchedDays.Count == 0)
            {
                continue;
            }
            var days = matchedDays.Select(day => new LocalUsageDay
            {
                Day = day.Day,
                TotalTokens = day.Tokens,
                CachedInputTokens = day.CachedInputTokens,
                EstimatedCostUSD = day.CostUSD,
                Models = day.Models ?? new List<LocalUsageDayModel>(),
                Hours = day.Hours,
                Estimated = session.Estimated,
            }).ToList();
            sessions.Add(new LocalUsageSession
            {
                Id = session.Id,
                DisplayTitle = session.Title ?? "",
                LatestActivity = session.LatestActivity,
                ParentSessionId = session.ParentSessionId is { } parent && byId.ContainsKey(parent) ? parent : null,
                Estimated = session.Estimated,
                Totals = new LocalUsageTotals
                {
                    TotalTokens = days.Sum(day => day.TotalTokens),
                    CachedInputTokens = days.Sum(day => day.CachedInputTokens ?? 0),
                },
                CostEstimate = new LocalCostEstimate { KnownUSD = days.Sum(day => day.EstimatedCostUSD ?? 0) },
                Daily = days,
            });
            foreach (var day in days)
            {
                if (!daily.TryGetValue(day.Day, out var total))
                {
                    daily[day.Day] = total = new LocalUsageDay { Day = day.Day };
                }
                total.TotalTokens += day.TotalTokens;
                total.Estimated |= day.Estimated;
                total.CachedInputTokens = (total.CachedInputTokens ?? 0) + (day.CachedInputTokens ?? 0);
                if (day.EstimatedCostUSD is { } cost)
                {
                    total.EstimatedCostUSD = (total.EstimatedCostUSD ?? 0) + cost;
                }
                if (day.Hours is { Count: > 0 } hours)
                {
                    if (!dailyHours.TryGetValue(day.Day, out var hMap))
                    {
                        dailyHours[day.Day] = hMap = new Dictionary<int, (long, double, bool)>();
                    }
                    foreach (var h in hours)
                    {
                        hMap.TryGetValue(h.Hour, out var acc);
                        acc.Tokens += h.Tokens;
                        if (h.EstimatedCostUSD is { } hc)
                        {
                            acc.Cost += hc;
                            acc.HasCost = true;
                        }
                        hMap[h.Hour] = acc;
                    }
                }
            }
        }
        foreach (var (dayKey, hMap) in dailyHours)
        {
            if (daily.TryGetValue(dayKey, out var total))
            {
                total.Hours = hMap
                    .OrderBy(kv => kv.Key)
                    .Select(kv => new LocalUsageHour
                    {
                        Hour = kv.Key,
                        Tokens = kv.Value.Tokens,
                        EstimatedCostUSD = kv.Value.HasCost ? kv.Value.Cost : null,
                    })
                    .ToList();
            }
        }
        return new LocalUsageSnapshot
        {
            Sessions = sessions,
            Daily = daily.Values.OrderBy(day => day.Day, System.StringComparer.Ordinal).ToList(),
        };
    }
}

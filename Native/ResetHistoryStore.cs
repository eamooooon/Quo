using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using CodexBar.Windows.Data;

namespace CodexBar.Windows.Native;

/// Persists observed weekly reset boundaries per (provider, account) so early/manual resets
/// (e.g. Codex rate-limit reset credits) accurately bound the previous cycle instead of assuming 7 days.
public static class ResetHistoryStore
{
    private static readonly object FileLock = new();
    private static readonly TimeSpan DedupeWindow = TimeSpan.FromHours(2);

    private sealed class HistoryFile
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, List<long>> StartsByKey { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static HistoryFile? cache;

    private static string FilePath => Path.Combine(AppSettings.Directory, "cache", "reset-history.json");

    private static HistoryFile LoadUnlocked()
    {
        if (cache != null)
        {
            return cache;
        }
        if (File.Exists(FilePath))
        {
            try
            {
                cache = JsonSerializer.Deserialize<HistoryFile>(File.ReadAllText(FilePath), NativeHttp.JsonOptions)
                    ?? new HistoryFile();
                return cache;
            }
            catch
            {
            }
        }
        cache = new HistoryFile();
        return cache;
    }

    private static void SaveUnlocked(HistoryFile file)
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
        }
    }

    private static string MakeKey(string provider, string? account) =>
        $"{provider}:{(string.IsNullOrWhiteSpace(account) ? "default" : account.Trim().ToLowerInvariant())}";

    public static void RecordFromPayload(ProviderPayload payload, string? accountKey = null)
    {
        if (payload.Provider is not ("codex" or "antigravity") || payload.Usage == null)
        {
            return;
        }

        var account = accountKey ?? payload.Account ?? payload.Usage.AccountEmail ?? payload.Usage.Identity?.AccountEmail;
        var candidates = new List<DateTimeOffset>();

        if (payload.Provider == "codex")
        {
            if (payload.Usage.Secondary?.ResetsAt is { } resetAt)
            {
                var mins = payload.Usage.Secondary.WindowMinutes is > 0 ? payload.Usage.Secondary.WindowMinutes.Value : 10080;
                candidates.Add(resetAt.AddMinutes(-mins));
            }
            if (payload.Usage.CodexResetCredits?.Credits is { Count: > 0 } credits)
            {
                foreach (var c in credits)
                {
                    if (c.RedeemedAt is { } redeemed)
                    {
                        candidates.Add(redeemed);
                    }
                }
            }
        }
        else if (payload.Provider == "antigravity" && payload.Usage.ExtraRateWindows is { Count: > 0 } extras)
        {
            var weekly = extras.FirstOrDefault(e =>
                e.Window?.ResetsAt != null && e.Window.WindowMinutes is >= 7200 && e.Title.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                ?? extras.FirstOrDefault(e => e.Window?.ResetsAt != null && e.Window.WindowMinutes is >= 7200);
            if (weekly?.Window?.ResetsAt is { } resetAt)
            {
                var mins = weekly.Window.WindowMinutes is > 0 ? weekly.Window.WindowMinutes.Value : 10080;
                candidates.Add(resetAt.AddMinutes(-mins));
            }
        }

        if (candidates.Count == 0)
        {
            return;
        }

        lock (FileLock)
        {
            var file = LoadUnlocked();
            var key = MakeKey(payload.Provider, account);
            if (!file.StartsByKey.TryGetValue(key, out var list))
            {
                file.StartsByKey[key] = list = new List<long>();
            }

            bool changed = false;
            foreach (var dt in candidates)
            {
                var sec = dt.ToUnixTimeSeconds();
                int idx = list.FindIndex(existing => Math.Abs(existing - sec) <= (long)DedupeWindow.TotalSeconds);
                if (idx >= 0)
                {
                    if (Math.Abs(list[idx] - sec) > 60)
                    {
                        list[idx] = sec;
                        changed = true;
                    }
                }
                else
                {
                    list.Add(sec);
                    changed = true;
                }
            }

            if (changed)
            {
                list.Sort();
                if (list.Count > 64)
                {
                    list.RemoveRange(0, list.Count - 64);
                }
                SaveUnlocked(file);
            }
        }
    }

    /// Returns the most recent observed cycle start strictly before `currentCycleStart` (by at least 2 hours),
    /// or null if no prior reset boundary has been recorded yet.
    public static DateTimeOffset? GetPreviousCycleStart(string provider, string? account, DateTimeOffset currentCycleStart)
    {
        lock (FileLock)
        {
            var file = LoadUnlocked();
            var key = MakeKey(provider, account);
            if (!file.StartsByKey.TryGetValue(key, out var list) || list.Count == 0)
            {
                return null;
            }
            var cutoff = currentCycleStart.ToUnixTimeSeconds() - (long)DedupeWindow.TotalSeconds;
            long? best = null;
            foreach (var sec in list)
            {
                if (sec < cutoff)
                {
                    best = sec;
                }
            }
            return best.HasValue ? DateTimeOffset.FromUnixTimeSeconds(best.Value) : null;
        }
    }
}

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
        public int Version { get; set; } = 2;
        public Dictionary<string, List<long>> StartsByKey { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<long, double>> MaxUsedByKey { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
        var candidates = new List<(DateTimeOffset Start, double? UsedPercent)>();

        if (payload.Provider == "codex")
        {
            if (payload.Usage.Secondary?.ResetsAt is { } resetAt)
            {
                var mins = payload.Usage.Secondary.WindowMinutes is > 0 ? payload.Usage.Secondary.WindowMinutes.Value : 10080;
                candidates.Add((resetAt.AddMinutes(-mins), payload.Usage.Secondary.UsedPercent));
            }
            if (payload.Usage.CodexResetCredits?.Credits is { Count: > 0 } credits)
            {
                foreach (var c in credits)
                {
                    if (c.RedeemedAt is { } redeemed)
                    {
                        candidates.Add((redeemed, null));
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
                candidates.Add((resetAt.AddMinutes(-mins), weekly.Window.UsedPercent));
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
            if (!file.MaxUsedByKey.TryGetValue(key, out var usedMap))
            {
                file.MaxUsedByKey[key] = usedMap = new Dictionary<long, double>();
            }

            bool changed = false;
            foreach (var (dt, usedPct) in candidates)
            {
                var sec = dt.ToUnixTimeSeconds();
                int idx = list.FindIndex(existing => Math.Abs(existing - sec) <= (long)DedupeWindow.TotalSeconds);
                long canonicalSec;
                if (idx >= 0)
                {
                    canonicalSec = list[idx];
                    if (Math.Abs(list[idx] - sec) > 60)
                    {
                        if (usedMap.TryGetValue(canonicalSec, out var oldVal))
                        {
                            usedMap.Remove(canonicalSec);
                            usedMap[sec] = oldVal;
                        }
                        list[idx] = sec;
                        canonicalSec = sec;
                        changed = true;
                    }
                }
                else
                {
                    list.Add(sec);
                    canonicalSec = sec;
                    changed = true;
                }

                if (usedPct.HasValue)
                {
                    var clamped = Math.Clamp(usedPct.Value, 0, 100);
                    // Detect mid-cycle quota refill/reset when the server keeps the same ResetsAt timestamp
                    // but UsedPercent drops sharply (e.g. 76.8% -> 5%).
                    var latestStart = list.Count > 0 ? list[^1] : canonicalSec;
                    if (usedMap.TryGetValue(latestStart, out var prevPeak) && prevPeak - clamped >= 15.0)
                    {
                        var resetNowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        if (Math.Abs(resetNowSec - latestStart) > (long)DedupeWindow.TotalSeconds)
                        {
                            list.Add(resetNowSec);
                            usedMap[resetNowSec] = clamped;
                            changed = true;
                        }
                    }
                    else
                    {
                        var activeSec = latestStart >= canonicalSec ? latestStart : canonicalSec;
                        if (!usedMap.TryGetValue(activeSec, out var prev) || clamped > prev + 0.05)
                        {
                            usedMap[activeSec] = clamped;
                            changed = true;
                        }
                    }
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

            if (payload.Provider == "codex" && (list.Count < 2 || usedMap.Count < list.Count))
            {
                SeedCodexFromRecentLogsUnlocked(file, key, list, usedMap);
            }
        }
    }

    private static void SeedCodexFromRecentLogsUnlocked(HistoryFile file, string key, List<long> list, Dictionary<long, double> usedMap)
    {
        try
        {
            var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME")?.Trim();
            if (string.IsNullOrEmpty(codexHome))
            {
                codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            }
            var sessionsRoot = Path.Combine(codexHome, "sessions");
            if (!Directory.Exists(sessionsRoot))
            {
                return;
            }
            var cutoffUtc = DateTime.UtcNow.AddDays(-21);
            var recentFiles = Directory.EnumerateFiles(sessionsRoot, "*.jsonl", SearchOption.AllDirectories)
                .Select(p => new FileInfo(p))
                .Where(f => f.LastWriteTimeUtc >= cutoffUtc && f.Length > 0)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(25)
                .ToList();

            var foundEntries = new List<(long StartSec, double? UsedPct)>();
            foreach (var fi in recentFiles)
            {
                try
                {
                    using var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs);
                    string? line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal))
                        {
                            continue;
                        }
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            if (doc.RootElement.TryGetProperty("payload", out var payloadEl)
                                && payloadEl.TryGetProperty("rate_limits", out var rl)
                                && rl.ValueKind == JsonValueKind.Object
                                && rl.TryGetProperty("secondary", out var sec)
                                && sec.ValueKind == JsonValueKind.Object)
                            {
                                var resetsAt = NativeHttp.ReadInt64(sec, "resets_at");
                                var winMin = NativeHttp.ReadInt64(sec, "window_minutes") ?? 10080;
                                var usedPct = NativeHttp.ReadDouble(sec, "used_percent");
                                if (resetsAt is > 0 && winMin > 0)
                                {
                                    foundEntries.Add((resetsAt.Value - winMin * 60, usedPct));
                                }
                            }
                        }
                        catch (JsonException)
                        {
                        }
                    }
                }
                catch (IOException)
                {
                }
            }

            bool changed = false;
            foreach (var (sec, usedPct) in foundEntries)
            {
                int idx = list.FindIndex(existing => Math.Abs(existing - sec) <= (long)DedupeWindow.TotalSeconds);
                long canonicalSec;
                if (idx < 0)
                {
                    list.Add(sec);
                    canonicalSec = sec;
                    changed = true;
                }
                else
                {
                    canonicalSec = list[idx];
                }
                if (usedPct.HasValue)
                {
                    var clamped = Math.Clamp(usedPct.Value, 0, 100);
                    if (!usedMap.TryGetValue(canonicalSec, out var prev) || clamped > prev + 0.05)
                    {
                        usedMap[canonicalSec] = clamped;
                        changed = true;
                    }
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
        catch
        {
        }
    }

    public static double? GetCycleMaxUsedPercent(string provider, string? account, DateTimeOffset cycleStart)
    {
        lock (FileLock)
        {
            var file = LoadUnlocked();
            var key = MakeKey(provider, account);
            if (!file.MaxUsedByKey.TryGetValue(key, out var usedMap) || usedMap.Count == 0)
            {
                return null;
            }
            var target = cycleStart.ToUnixTimeSeconds();
            var tol = (long)DedupeWindow.TotalSeconds;
            double? best = null;
            long bestDist = long.MaxValue;
            foreach (var (sec, pct) in usedMap)
            {
                var dist = Math.Abs(sec - target);
                if (dist <= tol && dist < bestDist)
                {
                    bestDist = dist;
                    best = pct;
                }
            }
            return best;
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

    /// Returns the latest observed cycle start falling after `nominalStart` and before `cycleEnd` (mid-cycle reset),
    /// or null if no mid-cycle reset was observed within this window.
    public static DateTimeOffset? GetLatestCycleStartInWindow(
        string provider,
        string? account,
        DateTimeOffset nominalStart,
        DateTimeOffset cycleEnd)
    {
        lock (FileLock)
        {
            var file = LoadUnlocked();
            var key = MakeKey(provider, account);
            if (!file.StartsByKey.TryGetValue(key, out var list) || list.Count == 0)
            {
                return null;
            }
            var minSec = nominalStart.ToUnixTimeSeconds() + (long)DedupeWindow.TotalSeconds;
            var maxSec = cycleEnd.ToUnixTimeSeconds();
            long? best = null;
            foreach (var sec in list)
            {
                if (sec > minSec && sec <= maxSec)
                {
                    best = sec;
                }
            }
            return best.HasValue ? DateTimeOffset.FromUnixTimeSeconds(best.Value) : null;
        }
    }
}

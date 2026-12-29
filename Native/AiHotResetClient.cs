using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodexBar.Windows.Native;

/// Lightweight client for AIHOT's free read-only reset-tracking API (`/api/v1/*-resets/recent`).
/// Only polls providers that are currently enabled in Quo to respect AIHOT's 150 req/hour/IP limit.
public sealed class AiHotResetClient
{
    public sealed class ResetEvent
    {
        public string Provider { get; set; } = "";
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string DisplayLabel { get; set; } = "";
        /// "announced", "in_progress", "confirmed", etc.
        public string Phase { get; set; } = "announced";
        public bool Expired { get; set; }
        public string? EstimateLabel { get; set; }
        public string? EstimateReason { get; set; }
        public string? Audience { get; set; }
        public string? Products { get; set; }
        public string? PostText { get; set; }
        public string? PostAuthor { get; set; }
        public string? PostUrl { get; set; }
        public string? PageUrl { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }

        public string BestUrl => !string.IsNullOrWhiteSpace(this.PostUrl) ? this.PostUrl! : (this.PageUrl ?? "https://aihot.news");

        /// True when this event should surface as a subtle live banner on the flyout card.
        public bool IsActiveBanner
        {
            get
            {
                if (this.Expired)
                {
                    return false;
                }
                if (this.Phase is "announced" or "in_progress")
                {
                    return true;
                }
                // Recently confirmed within the last 6 hours is still useful to glance at.
                var ts = this.UpdatedAt ?? this.CreatedAt;
                return ts.HasValue && (DateTimeOffset.Now - ts.Value) < TimeSpan.FromHours(6);
            }
        }
    }

    public sealed class ProviderFeed
    {
        public string Provider { get; set; } = "";
        public DateTimeOffset? CheckedAt { get; set; }
        public string? Error { get; set; }
        public List<ResetEvent> Events { get; set; } = new();
    }

    private sealed class CacheFile
    {
        public int Version { get; set; } = 1;
        public bool Initialized { get; set; }
        public Dictionary<string, ProviderFeed> Feeds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> SeenSignatures { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly Dictionary<string, (string RecentUrl, string PageUrl)> Endpoints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["codex"] = ("https://aihot.news/api/v1/codex-resets/recent", "https://aihot.news/codex-reset"),
        ["antigravity"] = ("https://aihot.news/api/v1/antigravity-resets/recent", "https://aihot.news/antigravity-reset"),
        ["claude"] = ("https://aihot.news/api/v1/claude-resets/recent", "https://aihot.news/claude-reset"),
        ["minimax"] = ("https://aihot.news/api/v1/minimax-resets/recent", "https://aihot.news/minimax-reset"),
    };

    private static readonly object FileLock = new();
    private CacheFile cache;

    public static string CachePath => Path.Combine(AppSettings.Directory, "cache", "aihot-resets.json");

    public static bool IsSupported(string provider) => Endpoints.ContainsKey(provider);

    public static string? PageUrlFor(string provider) =>
        Endpoints.TryGetValue(provider, out var ep) ? ep.PageUrl : null;

    public AiHotResetClient()
    {
        this.cache = LoadCache();
    }

    public ProviderFeed? GetFeed(string provider)
    {
        lock (FileLock)
        {
            return this.cache.Feeds.TryGetValue(provider, out var feed) ? feed : null;
        }
    }

    public ResetEvent? GetActiveBannerEvent(string provider)
    {
        var feed = this.GetFeed(provider);
        return feed?.Events.FirstOrDefault(e => e.IsActiveBanner);
    }

    /// Polls only the given enabled & supported providers. Returns newly discovered/updated events that should trigger notifications.
    public async Task<List<ResetEvent>> RefreshAsync(IEnumerable<string> enabledProviders, CancellationToken ct = default)
    {
        var targets = enabledProviders
            .Where(IsSupported)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (targets.Count == 0)
        {
            return new List<ResetEvent>();
        }

        var tasks = targets.Select(p => FetchProviderAsync(p, ct)).ToList();
        var results = await Task.WhenAll(tasks);

        var newlyDetected = new List<ResetEvent>();
        lock (FileLock)
        {
            var wasInitialized = this.cache.Initialized;
            foreach (var feed in results)
            {
                if (feed.Error != null && this.cache.Feeds.TryGetValue(feed.Provider, out var prev) && prev.Events.Count > 0)
                {
                    // Keep previously cached events on transient network error, just attach error status.
                    prev.Error = feed.Error;
                    continue;
                }
                this.cache.Feeds[feed.Provider] = feed;

                foreach (var ev in feed.Events.Take(5))
                {
                    var key = $"{feed.Provider}:{ev.Id}";
                    var sig = $"{ev.Phase}|{ev.UpdatedAt?.ToUnixTimeSeconds() ?? 0}|{ev.Title}";
                    var isNew = !this.cache.SeenSignatures.TryGetValue(key, out var oldSig) || oldSig != sig;
                    this.cache.SeenSignatures[key] = sig;

                    // Do not flood the user with historical events on the very first run.
                    if (wasInitialized && isNew && !ev.Expired)
                    {
                        newlyDetected.Add(ev);
                    }
                }
            }
            this.cache.Initialized = true;
            SaveCacheUnlocked(this.cache);
        }

        return newlyDetected;
    }

    private static async Task<ProviderFeed> FetchProviderAsync(string provider, CancellationToken ct)
    {
        var (url, defaultPageUrl) = Endpoints[provider];
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("Quo/1.0");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await NativeHttp.Shared.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new ProviderFeed
                {
                    Provider = provider,
                    CheckedAt = DateTimeOffset.Now,
                    Error = $"HTTP {(int)resp.StatusCode}",
                };
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var checkedAt = ParseTimestamp(NativeHttp.ReadString(root, "checkedAt")) ?? DateTimeOffset.Now;
            var events = new List<ResetEvent>();

            if (root.TryGetProperty("events", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var ev = ParseEvent(provider, item, defaultPageUrl);
                    if (ev != null)
                    {
                        events.Add(ev);
                    }
                    if (events.Count >= 10)
                    {
                        break;
                    }
                }
            }

            return new ProviderFeed
            {
                Provider = provider,
                CheckedAt = checkedAt,
                Events = events,
            };
        }
        catch (Exception ex)
        {
            return new ProviderFeed
            {
                Provider = provider,
                CheckedAt = DateTimeOffset.Now,
                Error = NativeHttp.FormatException(ex),
            };
        }
    }

    private static ResetEvent? ParseEvent(string provider, JsonElement item, string defaultPageUrl)
    {
        var id = NativeHttp.ReadString(item, "id");
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        var phase = NativeHttp.ReadString(item, "status") ?? "announced";
        var expired = false;
        string? audience = null;
        string? products = null;
        if (item.TryGetProperty("presentation", out var pres) && pres.ValueKind == JsonValueKind.Object)
        {
            phase = NativeHttp.ReadString(pres, "phase", "status") ?? phase;
            expired = NativeHttp.ReadBool(pres, "expired") ?? false;
            audience = NativeHttp.ReadString(pres, "audienceZh", "scopeLabel");
            products = NativeHttp.ReadString(pres, "productsZh");
        }

        string? estimateLabel = null;
        string? estimateReason = null;
        if (item.TryGetProperty("estimate", out var est) && est.ValueKind == JsonValueKind.Object)
        {
            estimateLabel = NativeHttp.ReadString(est, "label");
            estimateReason = NativeHttp.ReadString(est, "reason");
        }
        if (string.IsNullOrEmpty(estimateLabel) && item.TryGetProperty("schedule", out var sched) && sched.ValueKind == JsonValueKind.Object)
        {
            estimateLabel = NativeHttp.ReadString(sched, "label");
        }

        string? postText = null;
        string? postAuthor = null;
        string? postUrl = null;
        if (item.TryGetProperty("posts", out var posts) && posts.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in posts.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) continue;
                postText = NativeHttp.ReadString(p, "text", "originalText");
                postAuthor = NativeHttp.ReadString(p, "author");
                postUrl = NativeHttp.ReadString(p, "url");
                break;
            }
        }

        return new ResetEvent
        {
            Provider = provider,
            Id = id,
            Title = NativeHttp.ReadString(item, "title") ?? NativeHttp.ReadString(item, "displayLabel") ?? "额度重置",
            DisplayLabel = NativeHttp.ReadString(item, "displayLabel", "label") ?? "额度重置",
            Phase = phase,
            Expired = expired,
            EstimateLabel = estimateLabel,
            EstimateReason = estimateReason,
            Audience = audience,
            Products = products,
            PostText = postText,
            PostAuthor = postAuthor,
            PostUrl = postUrl,
            PageUrl = NativeHttp.ReadString(item, "url") ?? defaultPageUrl,
            CreatedAt = ParseTimestamp(NativeHttp.ReadString(item, "createdAt")),
            UpdatedAt = ParseTimestamp(NativeHttp.ReadString(item, "updatedAt")),
        };
    }

    private static DateTimeOffset? ParseTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt) ? dt : null;
    }

    private static CacheFile LoadCache()
    {
        lock (FileLock)
        {
            if (File.Exists(CachePath))
            {
                try
                {
                    return JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(CachePath), NativeHttp.JsonOptions)
                        ?? new CacheFile();
                }
                catch
                {
                }
            }
            return new CacheFile();
        }
    }

    private static void SaveCacheUnlocked(CacheFile file)
    {
        try
        {
            var dir = Path.GetDirectoryName(CachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = CachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file));
            File.Move(tmp, CachePath, overwrite: true);
        }
        catch
        {
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexBar.Windows.Native;

/// Loads per-million-token model pricing from the cached `models-dev-v1.json` catalog
/// (plus built-in fallbacks) and computes exact per-request USD costs including >200k context tiers.
public sealed class PricingCatalog
{
    public sealed record ModelRates(
        double InputPerM,
        double OutputPerM,
        double CacheReadPerM,
        double CacheWritePerM,
        ModelRates? Over200k = null);

    private readonly Dictionary<string, ModelRates> models = new(StringComparer.OrdinalIgnoreCase);

    private static int backgroundRefreshStarted;
    private static readonly TimeSpan PricingCacheTtl = TimeSpan.FromHours(24);
    private const string ModelsDevApiUrl = "https://models.dev/api.json";

    public static string PrimaryCachePath =>
        Path.Combine(AppSettings.Directory, "model-pricing", "models-dev-v1.json");

    public static PricingCatalog LoadDefault()
    {
        var catalog = new PricingCatalog();
        catalog.LoadBuiltins();
        foreach (var path in CandidatePaths())
        {
            if (File.Exists(path))
            {
                catalog.TryLoadModelsDevFile(path);
                break;
            }
        }
        MaybeTriggerBackgroundRefresh();
        return catalog;
    }

    private static void MaybeTriggerBackgroundRefresh()
    {
        if (System.Threading.Interlocked.Exchange(ref backgroundRefreshStarted, 1) != 0)
        {
            return;
        }
        var target = PrimaryCachePath;
        if (File.Exists(target) && DateTime.UtcNow - File.GetLastWriteTimeUtc(target) < PricingCacheTtl)
        {
            return;
        }
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var resp = await NativeHttp.Shared.GetAsync(ModelsDevApiUrl, cts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    return;
                }
                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                if (body.Length < 1000)
                {
                    return;
                }
                var dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                var tmp = target + ".tmp";
                await File.WriteAllTextAsync(tmp, body, cts.Token);
                File.Move(tmp, target, overwrite: true);
            }
            catch
            {
                // Keep built-in or previously cached pricing on network failure.
            }
        });
    }

    private static IEnumerable<string> CandidatePaths()
    {
        yield return Path.Combine(AppSettings.Directory, "model-pricing", "models-dev-v1.json");
        yield return Path.Combine(Path.GetTempPath(), "CodexBar", "model-pricing", "models-dev-v1.json");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(local, "Temp", "CodexBar", "model-pricing", "models-dev-v1.json");
    }

    private void LoadBuiltins()
    {
        // Fallback rates ($ per 1M tokens) in case models-dev-v1.json is absent.
        this.models["gpt-5"] = new ModelRates(1.25, 10.0, 0.125, 0);
        this.models["gpt-5-codex"] = new ModelRates(1.25, 10.0, 0.125, 0);
        this.models["gpt-5.4"] = new ModelRates(2.5, 15.0, 0.25, 0, new ModelRates(5.0, 22.5, 0.5, 0));
        this.models["gpt-5.4-mini"] = new ModelRates(0.75, 4.5, 0.075, 0);
        this.models["gpt-6-luna"] = new ModelRates(0.1, 0.5, 0.01, 0.125, new ModelRates(0.2, 0.75, 0.02, 0.25));
        this.models["gpt-6.1-sol"] = new ModelRates(2.0, 10.0, 0.1, 2.5, new ModelRates(4.0, 15.0, 0.2, 5.0));
        this.models["gpt-6.2-sol"] = new ModelRates(2.0, 10.0, 0.1, 2.5, new ModelRates(4.0, 15.0, 0.2, 5.0));
        this.models["gpt-6.3-astra"] = new ModelRates(8.0, 40.0, 0.4, 10.0, new ModelRates(16.0, 60.0, 0.8, 20.0));
        // Antigravity / Gemini / Claude fallbacks ($ per 1M tokens)
        this.models["gemini-2.5-flash"] = new ModelRates(0.3, 2.5, 0.03, 0);
        this.models["gemini-2.5-flash-lite"] = new ModelRates(0.1, 0.4, 0.01, 0);
        this.models["gemini-2.5-pro"] = new ModelRates(1.25, 10.0, 0.125, 0, new ModelRates(2.5, 15.0, 0.25, 0));
        this.models["gemini-4-neon"] = new ModelRates(2.0, 12.0, 0.2, 0, new ModelRates(4.0, 18.0, 0.4, 0));
        this.models["gemini-4-hydrogen"] = new ModelRates(0.5, 3.0, 0.05, 0);
        this.models["gemini-4-carbon"] = new ModelRates(1.25, 10.0, 0.125, 0);
        this.models["gemini-4-helium"] = new ModelRates(0.5, 3.0, 0.05, 0);
        this.models["claude-sonnet-4-5"] = new ModelRates(3.0, 15.0, 0.3, 3.75);
        this.models["claude-opus-4-5"] = new ModelRates(5.0, 25.0, 0.5, 6.25);
        this.models["claude-opus-4-6"] = new ModelRates(5.0, 25.0, 0.5, 6.25);
    }

    private void TryLoadModelsDevFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            JsonElement providers;
            if (doc.RootElement.TryGetProperty("catalog", out var catalog)
                && catalog.TryGetProperty("providers", out var wrappedProviders)
                && wrappedProviders.ValueKind == JsonValueKind.Object)
            {
                providers = wrappedProviders;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                providers = doc.RootElement;
            }
            else
            {
                return;
            }

            // Load other providers first, then OpenAI/Anthropic/Google so canonical provider rates win.
            foreach (var provider in providers.EnumerateObject())
            {
                if (provider.Name is "openai" or "anthropic" or "google")
                {
                    continue;
                }
                this.IngestProviderModels(provider.Value, overwrite: false);
            }
            foreach (var preferred in new[] { "google", "anthropic", "openai" })
            {
                if (providers.TryGetProperty(preferred, out var providerObj))
                {
                    this.IngestProviderModels(providerObj, overwrite: true);
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
        }
    }

    private void IngestProviderModels(JsonElement providerObj, bool overwrite)
    {
        if (!providerObj.TryGetProperty("models", out var modelsObj) || modelsObj.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        foreach (var modelProp in modelsObj.EnumerateObject())
        {
            if (!modelProp.Value.TryGetProperty("cost", out var costObj) || costObj.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var rates = ParseRates(costObj);
            if (rates == null)
            {
                continue;
            }
            if (overwrite || !this.models.ContainsKey(modelProp.Name))
            {
                this.models[modelProp.Name] = rates;
            }
        }
    }

    private static ModelRates? ParseRates(JsonElement costObj)
    {
        var hasInput = TryGetDouble(costObj, "input", out var input);
        var hasOutput = TryGetDouble(costObj, "output", out var output);
        if (!hasInput && !hasOutput)
        {
            return null;
        }
        TryGetDouble(costObj, "cache_read", out var cacheRead);
        TryGetDouble(costObj, "cache_write", out var cacheWrite);
        ModelRates? over200k = null;
        if (costObj.TryGetProperty("context_over_200k", out var tierObj) && tierObj.ValueKind == JsonValueKind.Object)
        {
            over200k = ParseRates(tierObj);
        }
        return new ModelRates(input, output, cacheRead, cacheWrite, over200k);
    }

    private static bool TryGetDouble(JsonElement obj, string name, out double value)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    public ModelRates? Resolve(string? rawModel)
    {
        if (string.IsNullOrWhiteSpace(rawModel))
        {
            return null;
        }
        var key = rawModel.Trim();
        if (this.models.TryGetValue(key, out var exact))
        {
            return exact;
        }
        if (key.StartsWith("openai/", StringComparison.OrdinalIgnoreCase))
        {
            key = key[7..];
            if (this.models.TryGetValue(key, out var stripped))
            {
                return stripped;
            }
        }
        // Strip date suffixes like -20250514 or -2025-05-14.
        var noDate = Regex.Replace(key, @"(-|\s)(\d{8}|\d{4}-\d{2}-\d{2})$", "");
        if (noDate != key && this.models.TryGetValue(noDate, out var byBase))
        {
            return byBase;
        }
        // Strip -codex suffix fallback.
        if (noDate.EndsWith("-codex", StringComparison.OrdinalIgnoreCase))
        {
            var baseName = noDate[..^6];
            if (this.models.TryGetValue(baseName, out var byCodexBase))
            {
                return byCodexBase;
            }
        }
        return null;
    }

    /// Computes USD cost for one Codex request. `inputTokens` is total prompt input (including `cachedInputTokens`).
    public double? EstimateCodexCostUSD(string? model, long inputTokens, long cachedInputTokens, long outputTokens, long cacheWriteTokens = 0)
    {
        var baseRates = this.Resolve(model);
        if (baseRates == null)
        {
            return null;
        }
        var totalInput = Math.Max(0, inputTokens);
        var cached = Math.Clamp(cachedInputTokens, 0, totalInput);
        var uncached = Math.Max(0, totalInput - cached);
        var output = Math.Max(0, outputTokens);
        var cacheWrite = Math.Max(0, cacheWriteTokens);

        var rates = totalInput > 200_000 && baseRates.Over200k != null ? baseRates.Over200k : baseRates;
        return (uncached * rates.InputPerM
            + cached * rates.CacheReadPerM
            + cacheWrite * rates.CacheWritePerM
            + output * rates.OutputPerM) / 1_000_000.0;
    }

    private static readonly string[] AntigravityRoutingSuffixes =
    {
        "-tiered", "-thinking", "-sonar", "-minimal", "-low", "-medium", "-xhigh", "-high", "-max",
    };

    /// Computes USD cost for one Antigravity request where `uncachedInputTokens` is separate from `cacheReadTokens`.
    public double? EstimateAntigravityCostUSD(string? model, long uncachedInputTokens, long cacheReadTokens, long outputTokens, long cacheWriteTokens = 0)
    {
        var baseRates = this.Resolve(model);
        if (baseRates == null && !string.IsNullOrWhiteSpace(model))
        {
            var trimmed = model.Trim();
            while (true)
            {
                var suffix = Array.Find(AntigravityRoutingSuffixes, s => trimmed.EndsWith(s, StringComparison.OrdinalIgnoreCase) && trimmed.Length > s.Length);
                if (suffix == null)
                {
                    break;
                }
                trimmed = trimmed[..^suffix.Length];
                baseRates = this.Resolve(trimmed);
                if (baseRates != null)
                {
                    break;
                }
            }
        }
        if (baseRates == null)
        {
            return null;
        }
        var uncached = Math.Max(0, uncachedInputTokens);
        var cached = Math.Max(0, cacheReadTokens);
        var output = Math.Max(0, outputTokens);
        var cacheWrite = Math.Max(0, cacheWriteTokens);
        var totalPrompt = uncached + cached;
        var rates = totalPrompt > 200_000 && baseRates.Over200k != null ? baseRates.Over200k : baseRates;
        return (uncached * rates.InputPerM
            + cached * rates.CacheReadPerM
            + cacheWrite * rates.CacheWritePerM
            + output * rates.OutputPerM) / 1_000_000.0;
    }
}

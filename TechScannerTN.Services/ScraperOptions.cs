using System;
using System.Collections.Generic;

namespace Hi_Trade.Services;

public sealed class ScraperOptions
{
    public const string SectionName = "Scraper";

    public double ScrapeIntervalHours { get; set; } = 6;
    public bool RunOnStartup { get; set; } = true;
    public int MaxDegreeOfParallelism { get; set; } = 3;
    public int RequestTimeoutSeconds { get; set; } = 30;
    public int MinRequestDelayMs { get; set; } = 150;
    public int MaxRequestDelayMs { get; set; } = 400;
    public int MaxPageRetries { get; set; } = 2;
    public int StartupStaggerSeconds { get; set; } = 2;
    public int IngestionChannelCapacity { get; set; } = 16;

    /// <summary>
    /// Optional per-retailer enable/disable flags keyed by retailer code or provider name
    /// (e.g., "MYTEK", "TUNISIANET", "SPACENET"). Missing entries default to enabled.
    /// </summary>
    public Dictionary<string, bool> EnabledRetailers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsRetailerEnabled(string retailerKey)
    {
        if (string.IsNullOrWhiteSpace(retailerKey) || EnabledRetailers is null || EnabledRetailers.Count == 0)
        {
            return true;
        }

        foreach (var (key, value) in EnabledRetailers)
        {
            if (string.Equals(key, retailerKey, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return true;
    }

    internal TimeSpan GetScrapeInterval() =>
        TimeSpan.FromHours(ScrapeIntervalHours > 0 ? ScrapeIntervalHours : 6);

    internal int GetEffectiveParallelism() => Math.Max(1, MaxDegreeOfParallelism);

    internal int GetEffectiveTimeoutSeconds() => Math.Max(5, RequestTimeoutSeconds);

    internal int GetEffectiveMaxPageRetries() => Math.Max(0, MaxPageRetries);

    internal int GetEffectiveChannelCapacity() => Math.Max(1, IngestionChannelCapacity);

    internal (int MinMs, int MaxMs) GetEffectiveDelayRangeMs()
    {
        var min = Math.Max(0, MinRequestDelayMs);
        var max = Math.Max(min, MaxRequestDelayMs);
        return (min, max);
    }
}

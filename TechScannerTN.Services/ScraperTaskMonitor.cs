using Hi_Trade.Models.DTOs;
using Hi_Trade.Services.Interfaces;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Hi_Trade.Services;

/// <summary>
/// Thread-safe singleton service tracking live execution state and progress of all active and recent scraper tasks.
/// Scrapers report lifecycle events into this instance, and SignalR/API consumers read immutable snapshots.
/// </summary>
public sealed class ScraperTaskMonitor : IScraperTaskMonitor
{
    private const int MaxActiveCategoryNames = 6;
    private const int MaxRecentEvents = 50;

    private readonly ConcurrentDictionary<string, TaskState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _eventsLock = new();
    private readonly Queue<ScraperMonitorEvent> _recentEventsQueue = new();

    private long _version;
    private long _eventSequence;

    public event Action? Changed;

    public long Version => Interlocked.Read(ref _version);

    public void RegisterKnownScraper(string retailerCode, string providerName)
    {
        var code = NormalizeCode(retailerCode);
        var state = _states.GetOrAdd(code, c => new TaskState(c, providerName));
        var changed = false;

        lock (state.Sync)
        {
            if (string.IsNullOrWhiteSpace(state.ProviderName) && !string.IsNullOrWhiteSpace(providerName))
            {
                state.ProviderName = providerName;
                state.LastUpdatedUtc = DateTime.UtcNow;
                changed = true;
            }
        }

        if (changed)
        {
            NotifyChanged();
        }
    }

    public void MarkSkipped(string retailerCode, string providerName, string reason)
    {
        var code = NormalizeCode(retailerCode);
        var state = _states.GetOrAdd(code, c => new TaskState(c, providerName));
        var now = DateTime.UtcNow;

        lock (state.Sync)
        {
            state.ProviderName = providerName;
            state.Status = ScraperTaskStatus.Skipped;
            state.ActiveCategories.Clear();
            state.StatusMessage = reason;
            state.LastUpdatedUtc = now;
        }

        RecordEvent(code, "INFO", reason);
        NotifyChanged();
    }

    public void StartRun(string retailerCode, string providerName, int? sessionId = null)
    {
        var code = NormalizeCode(retailerCode);
        var state = _states.GetOrAdd(code, c => new TaskState(c, providerName));
        var now = DateTime.UtcNow;

        lock (state.Sync)
        {
            state.ProviderName = providerName;
            state.SessionId = sessionId;
            state.Status = ScraperTaskStatus.DiscoveringCategories;
            state.StartedAtUtc = now;
            state.FinishedAtUtc = null;
            state.LastUpdatedUtc = now;
            state.TotalCategoriesDiscovered = 0;
            state.TotalCategoriesToCrawl = 0;
            state.CategoriesCompleted = 0;
            state.CategoriesFailed = 0;
            state.PagesFetched = 0;
            state.EmptyProductPages = 0;
            state.ActiveCategories.Clear();
            state.ItemsDiscovered = 0;
            state.ItemsIngested = 0;
            state.ItemsNew = 0;
            state.ItemsUpdated = 0;
            state.PriceChanges = 0;
            state.LastError = null;
            state.StatusMessage = "Discovering categories...";
        }

        var sessionLabel = sessionId.HasValue ? $" (session #{sessionId.Value})" : string.Empty;
        RecordEvent(code, "INFO", $"Scrape started{sessionLabel}.");
        NotifyChanged();
    }

    public void SetCategoriesDiscovered(string retailerCode, int totalDiscovered, int totalToCrawl)
    {
        var code = NormalizeCode(retailerCode);
        if (!_states.TryGetValue(code, out var state))
        {
            return;
        }

        lock (state.Sync)
        {
            state.TotalCategoriesDiscovered = Math.Max(0, totalDiscovered);
            state.TotalCategoriesToCrawl = Math.Max(0, totalToCrawl);
            state.Status = totalToCrawl > 0
                ? ScraperTaskStatus.ScrapingCategories
                : ScraperTaskStatus.Starting;
            state.StatusMessage = totalToCrawl > 0
                ? $"Crawling {totalToCrawl} leaf categories ({totalDiscovered} total)."
                : $"Discovered {totalDiscovered} categories; 0 leaf categories to crawl.";
            state.LastUpdatedUtc = DateTime.UtcNow;
        }

        RecordEvent(code, totalToCrawl > 0 ? "INFO" : "WARN", $"Discovered {totalDiscovered} categories ({totalToCrawl} leaf).");
        NotifyChanged();
    }

    public void CategoryStarted(string retailerCode, string categoryTitle)
    {
        var code = NormalizeCode(retailerCode);
        if (!_states.TryGetValue(code, out var state))
        {
            return;
        }

        var label = string.IsNullOrWhiteSpace(categoryTitle) ? "Unnamed category" : categoryTitle.Trim();

        lock (state.Sync)
        {
            state.ActiveCategories.Add(label);
            if (state.Status is ScraperTaskStatus.Starting or ScraperTaskStatus.DiscoveringCategories)
            {
                state.Status = ScraperTaskStatus.ScrapingCategories;
            }
            state.LastUpdatedUtc = DateTime.UtcNow;
        }

        NotifyChanged();
    }

    public void PageFetched(string retailerCode, int itemsParsed, bool wasEmptyPage = false)
    {
        var code = NormalizeCode(retailerCode);
        if (!_states.TryGetValue(code, out var state))
        {
            return;
        }

        lock (state.Sync)
        {
            state.PagesFetched++;
            state.ItemsDiscovered += Math.Max(0, itemsParsed);
            if (wasEmptyPage)
            {
                state.EmptyProductPages++;
            }
            state.LastUpdatedUtc = DateTime.UtcNow;
        }

        NotifyChanged();
    }

    public void CategoryCompleted(string retailerCode, string categoryTitle, bool succeeded, string? error = null)
    {
        var code = NormalizeCode(retailerCode);
        if (!_states.TryGetValue(code, out var state))
        {
            return;
        }

        var label = string.IsNullOrWhiteSpace(categoryTitle) ? "Unnamed category" : categoryTitle.Trim();

        lock (state.Sync)
        {
            state.ActiveCategories.Remove(label);
            if (succeeded)
            {
                state.CategoriesCompleted++;
            }
            else
            {
                state.CategoriesFailed++;
                if (!string.IsNullOrWhiteSpace(error))
                {
                    state.LastError = error;
                }
            }
            state.LastUpdatedUtc = DateTime.UtcNow;
        }

        if (!succeeded)
        {
            RecordEvent(code, "WARN", error ?? $"Failed to fetch category '{label}'.");
        }

        NotifyChanged();
    }

    public void AddIngestionMetrics(
        string retailerCode,
        int ingested,
        int newCount,
        int updated,
        int priceChanges)
    {
        var code = NormalizeCode(retailerCode);
        if (!_states.TryGetValue(code, out var state))
        {
            return;
        }

        lock (state.Sync)
        {
            state.ItemsIngested += Math.Max(0, ingested);
            state.ItemsNew += Math.Max(0, newCount);
            state.ItemsUpdated += Math.Max(0, updated);
            state.PriceChanges += Math.Max(0, priceChanges);
            state.LastUpdatedUtc = DateTime.UtcNow;
        }

        NotifyChanged();
    }

    public void SetStatus(string retailerCode, ScraperTaskStatus status, string? statusMessage = null)
    {
        var code = NormalizeCode(retailerCode);
        if (!_states.TryGetValue(code, out var state))
        {
            return;
        }

        lock (state.Sync)
        {
            state.Status = status;
            if (statusMessage is not null)
            {
                state.StatusMessage = statusMessage;
            }
            state.LastUpdatedUtc = DateTime.UtcNow;
        }

        if (!string.IsNullOrWhiteSpace(statusMessage))
        {
            RecordEvent(code, "INFO", statusMessage);
        }

        NotifyChanged();
    }

    public void CompleteRun(
        string retailerCode,
        ScraperTaskStatus finalStatus,
        string? errorMessage = null,
        string? statusMessage = null)
    {
        var code = NormalizeCode(retailerCode);
        if (!_states.TryGetValue(code, out var state))
        {
            return;
        }

        var now = DateTime.UtcNow;
        string summary;
        string level;

        lock (state.Sync)
        {
            state.Status = finalStatus;
            state.FinishedAtUtc = now;
            state.LastUpdatedUtc = now;
            state.ActiveCategories.Clear();
            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                state.LastError = errorMessage;
            }

            summary = statusMessage ?? finalStatus switch
            {
                ScraperTaskStatus.Completed => $"Completed: {state.ItemsIngested} ingested ({state.ItemsNew} new, {state.PriceChanges} price changes).",
                ScraperTaskStatus.CompletedWithErrors => errorMessage ?? $"Completed with {state.CategoriesFailed} failed categories.",
                ScraperTaskStatus.Cancelled => "Scrape cancelled.",
                ScraperTaskStatus.Failed => errorMessage ?? "Scrape failed.",
                _ => finalStatus.ToString()
            };

            state.StatusMessage = summary;

            level = finalStatus switch
            {
                ScraperTaskStatus.Failed => "ERROR",
                ScraperTaskStatus.CompletedWithErrors or ScraperTaskStatus.Cancelled => "WARN",
                _ => "INFO"
            };
        }

        RecordEvent(code, level, summary);
        NotifyChanged();
    }

    public ScraperTaskSnapshot? GetSnapshot(string retailerCode)
    {
        var code = NormalizeCode(retailerCode);
        return _states.TryGetValue(code, out var state)
            ? BuildSnapshot(state, DateTime.UtcNow)
            : null;
    }

    public IReadOnlyList<ScraperTaskSnapshot> GetAllSnapshots()
    {
        var now = DateTime.UtcNow;
        return _states.Values
            .OrderBy(s => s.RetailerCode, StringComparer.OrdinalIgnoreCase)
            .Select(s => BuildSnapshot(s, now))
            .ToArray();
    }

    public ScraperMonitorOverviewDto GetOverview()
    {
        var now = DateTime.UtcNow;
        var tasks = _states.Values
            .OrderBy(s => s.RetailerCode, StringComparer.OrdinalIgnoreCase)
            .Select(s => BuildSnapshot(s, now))
            .ToArray();

        ScraperMonitorEvent[] events;
        lock (_eventsLock)
        {
            events = _recentEventsQueue.Reverse().ToArray();
        }

        return new ScraperMonitorOverviewDto(
            Version: Version,
            ServerTimeUtc: now,
            ActiveCount: tasks.Count(t => t.IsRunning),
            TotalCount: tasks.Length,
            TotalItemsIngested: tasks.Sum(t => t.ItemsIngested),
            TotalPriceChanges: tasks.Sum(t => t.PriceChanges),
            TotalCategoriesCompleted: tasks.Sum(t => t.CategoriesCompleted),
            TotalCategoriesToCrawl: tasks.Sum(t => t.TotalCategoriesToCrawl),
            Tasks: tasks,
            RecentEvents: events);
    }

    private static ScraperTaskSnapshot BuildSnapshot(TaskState state, DateTime now)
    {
        lock (state.Sync)
        {
            var isRunning = state.Status is
                ScraperTaskStatus.Starting or
                ScraperTaskStatus.DiscoveringCategories or
                ScraperTaskStatus.ScrapingCategories or
                ScraperTaskStatus.DeactivatingStale;

            double? elapsedSeconds = state.StartedAtUtc.HasValue
                ? Math.Max(0, ((state.FinishedAtUtc ?? now) - state.StartedAtUtc.Value).TotalSeconds)
                : null;

            double progress = state.Status is ScraperTaskStatus.Completed or ScraperTaskStatus.CompletedWithErrors
                ? 100.0
                : state.TotalCategoriesToCrawl > 0
                    ? Math.Min(100.0, Math.Round(
                        (double)(state.CategoriesCompleted + state.CategoriesFailed) / state.TotalCategoriesToCrawl * 100.0,
                        1))
                    : 0.0;

            return new ScraperTaskSnapshot(
                RetailerCode: state.RetailerCode,
                ProviderName: state.ProviderName,
                SessionId: state.SessionId,
                Status: state.Status,
                StartedAtUtc: state.StartedAtUtc,
                FinishedAtUtc: state.FinishedAtUtc,
                LastUpdatedUtc: state.LastUpdatedUtc,
                ElapsedSeconds: elapsedSeconds.HasValue ? Math.Round(elapsedSeconds.Value, 1) : null,
                TotalCategoriesDiscovered: state.TotalCategoriesDiscovered,
                TotalCategoriesToCrawl: state.TotalCategoriesToCrawl,
                CategoriesCompleted: state.CategoriesCompleted,
                CategoriesFailed: state.CategoriesFailed,
                PagesFetched: state.PagesFetched,
                EmptyProductPages: state.EmptyProductPages,
                ActiveCategoriesCount: state.ActiveCategories.Count,
                CurrentCategories: state.ActiveCategories.Take(MaxActiveCategoryNames).ToArray(),
                ItemsDiscovered: state.ItemsDiscovered,
                ItemsIngested: state.ItemsIngested,
                ItemsNew: state.ItemsNew,
                ItemsUpdated: state.ItemsUpdated,
                PriceChanges: state.PriceChanges,
                ProgressPercentage: progress,
                LastError: state.LastError,
                StatusMessage: state.StatusMessage,
                IsRunning: isRunning);
        }
    }

    private void RecordEvent(string retailerCode, string level, string message)
    {
        lock (_eventsLock)
        {
            var seq = Interlocked.Increment(ref _eventSequence);
            _recentEventsQueue.Enqueue(new ScraperMonitorEvent(
                Sequence: seq,
                TimestampUtc: DateTime.UtcNow,
                RetailerCode: retailerCode,
                Level: level,
                Message: message));

            while (_recentEventsQueue.Count > MaxRecentEvents)
            {
                _recentEventsQueue.Dequeue();
            }
        }
    }

    private void NotifyChanged()
    {
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
    }

    private static string NormalizeCode(string retailerCode) =>
        string.IsNullOrWhiteSpace(retailerCode)
            ? "UNKNOWN"
            : retailerCode.Trim().ToUpperInvariant();

    private sealed class TaskState
    {
        public object Sync { get; } = new();
        public string RetailerCode { get; }
        public string ProviderName { get; set; }
        public int? SessionId { get; set; }
        public ScraperTaskStatus Status { get; set; } = ScraperTaskStatus.Idle;
        public DateTime? StartedAtUtc { get; set; }
        public DateTime? FinishedAtUtc { get; set; }
        public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
        public int TotalCategoriesDiscovered { get; set; }
        public int TotalCategoriesToCrawl { get; set; }
        public int CategoriesCompleted { get; set; }
        public int CategoriesFailed { get; set; }
        public int PagesFetched { get; set; }
        public int EmptyProductPages { get; set; }
        public List<string> ActiveCategories { get; } = new();
        public int ItemsDiscovered { get; set; }
        public int ItemsIngested { get; set; }
        public int ItemsNew { get; set; }
        public int ItemsUpdated { get; set; }
        public int PriceChanges { get; set; }
        public string? LastError { get; set; }
        public string? StatusMessage { get; set; }

        public TaskState(string retailerCode, string providerName)
        {
            RetailerCode = retailerCode;
            ProviderName = string.IsNullOrWhiteSpace(providerName) ? retailerCode : providerName;
        }
    }
}

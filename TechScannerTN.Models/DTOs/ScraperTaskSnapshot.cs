using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Hi_Trade.Models.DTOs;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ScraperTaskStatus
{
    Idle = 0,
    Starting = 1,
    DiscoveringCategories = 2,
    ScrapingCategories = 3,
    DeactivatingStale = 4,
    Completed = 5,
    CompletedWithErrors = 6,
    Failed = 7,
    Cancelled = 8,
    Skipped = 9
}

public sealed record ScraperTaskSnapshot(
    string RetailerCode,
    string ProviderName,
    int? SessionId,
    ScraperTaskStatus Status,
    DateTime? StartedAtUtc,
    DateTime? FinishedAtUtc,
    DateTime LastUpdatedUtc,
    double? ElapsedSeconds,
    int TotalCategoriesDiscovered,
    int TotalCategoriesToCrawl,
    int CategoriesCompleted,
    int CategoriesFailed,
    int PagesFetched,
    int EmptyProductPages,
    int ActiveCategoriesCount,
    IReadOnlyList<string> CurrentCategories,
    int ItemsDiscovered,
    int ItemsIngested,
    int ItemsNew,
    int ItemsUpdated,
    int PriceChanges,
    double ProgressPercentage,
    string? LastError,
    string? StatusMessage,
    bool IsRunning);

public sealed record ScraperMonitorEvent(
    long Sequence,
    DateTime TimestampUtc,
    string RetailerCode,
    string Level,
    string Message);

public sealed record ScraperMonitorOverviewDto(
    long Version,
    DateTime ServerTimeUtc,
    int ActiveCount,
    int TotalCount,
    int TotalItemsIngested,
    int TotalPriceChanges,
    int TotalCategoriesCompleted,
    int TotalCategoriesToCrawl,
    IReadOnlyList<ScraperTaskSnapshot> Tasks,
    IReadOnlyList<ScraperMonitorEvent> RecentEvents);

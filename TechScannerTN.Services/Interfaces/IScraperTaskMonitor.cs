using Hi_Trade.Models.DTOs;
using System;
using System.Collections.Generic;

namespace Hi_Trade.Services.Interfaces;

/// <summary>
/// Singleton monitor tracking live execution state and progress of all active and recent scraper tasks.
/// </summary>
public interface IScraperTaskMonitor
{
    /// <summary>
    /// Raised (outside internal locks) whenever any scraper state changes.
    /// </summary>
    event Action? Changed;

    long Version { get; }

    void RegisterKnownScraper(string retailerCode, string providerName);
    void MarkSkipped(string retailerCode, string providerName, string reason);
    void StartRun(string retailerCode, string providerName, int? sessionId = null);
    void SetCategoriesDiscovered(string retailerCode, int totalDiscovered, int totalToCrawl);
    void CategoryStarted(string retailerCode, string categoryTitle);
    void PageFetched(string retailerCode, int itemsParsed, bool wasEmptyPage = false);
    void CategoryCompleted(string retailerCode, string categoryTitle, bool succeeded, string? error = null);
    void AddIngestionMetrics(string retailerCode, int ingested, int newCount, int updated, int priceChanges);
    void SetStatus(string retailerCode, ScraperTaskStatus status, string? statusMessage = null);
    void CompleteRun(string retailerCode, ScraperTaskStatus finalStatus, string? errorMessage = null, string? statusMessage = null);
    ScraperTaskSnapshot? GetSnapshot(string retailerCode);
    IReadOnlyList<ScraperTaskSnapshot> GetAllSnapshots();
    ScraperMonitorOverviewDto GetOverview();
}

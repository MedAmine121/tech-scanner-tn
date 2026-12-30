using Hi_Trade.Models.DTOs;
using Hi_Trade.Services;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Hi_Trade.Tests;

public class ScraperTaskMonitorTests
{
    [Fact]
    public void Lifecycle_TracksProgressMetricsAndCompletion()
    {
        var monitor = new ScraperTaskMonitor();
        var changeCount = 0;
        monitor.Changed += () => changeCount++;

        monitor.RegisterKnownScraper("mytek", "MyTek");
        var initial = monitor.GetSnapshot("MYTEK");
        Assert.NotNull(initial);
        Assert.Equal(ScraperTaskStatus.Idle, initial!.Status);
        Assert.False(initial.IsRunning);

        monitor.StartRun("mytek", "MyTek", sessionId: 42);
        var started = monitor.GetSnapshot("MYTEK")!;
        Assert.Equal(42, started.SessionId);
        Assert.Equal(ScraperTaskStatus.DiscoveringCategories, started.Status);
        Assert.True(started.IsRunning);

        monitor.SetCategoriesDiscovered("MYTEK", totalDiscovered: 10, totalToCrawl: 4);
        monitor.CategoryStarted("MYTEK", "Laptops");
        monitor.CategoryStarted("MYTEK", "GPUs");
        monitor.PageFetched("MYTEK", itemsParsed: 20, wasEmptyPage: false);
        monitor.PageFetched("MYTEK", itemsParsed: 0, wasEmptyPage: true);
        monitor.AddIngestionMetrics("MYTEK", ingested: 18, newCount: 5, updated: 10, priceChanges: 3);
        monitor.CategoryCompleted("MYTEK", "Laptops", succeeded: true);

        var midRun = monitor.GetSnapshot("MYTEK")!;
        Assert.Equal(ScraperTaskStatus.ScrapingCategories, midRun.Status);
        Assert.True(midRun.IsRunning);
        Assert.Equal(1, midRun.CategoriesCompleted);
        Assert.Equal(0, midRun.CategoriesFailed);
        Assert.Equal(2, midRun.PagesFetched);
        Assert.Equal(1, midRun.EmptyProductPages);
        Assert.Equal(20, midRun.ItemsDiscovered);
        Assert.Equal(18, midRun.ItemsIngested);
        Assert.Equal(5, midRun.ItemsNew);
        Assert.Equal(10, midRun.ItemsUpdated);
        Assert.Equal(3, midRun.PriceChanges);
        Assert.Equal(1, midRun.ActiveCategoriesCount);
        Assert.Equal(new[] { "GPUs" }, midRun.CurrentCategories);
        Assert.Equal(25.0, midRun.ProgressPercentage);

        monitor.CategoryCompleted("MYTEK", "GPUs", succeeded: false, error: "503 Service Unavailable");
        monitor.CompleteRun("MYTEK", ScraperTaskStatus.CompletedWithErrors, "1 of 4 categories failed.");

        var done = monitor.GetSnapshot("MYTEK")!;
        Assert.Equal(ScraperTaskStatus.CompletedWithErrors, done.Status);
        Assert.False(done.IsRunning);
        Assert.NotNull(done.FinishedAtUtc);
        Assert.Equal(0, done.ActiveCategoriesCount);
        Assert.Equal(1, done.CategoriesFailed);
        Assert.Equal(100.0, done.ProgressPercentage);
        Assert.Equal("1 of 4 categories failed.", done.LastError);
        Assert.True(changeCount >= 8);

        var overview = monitor.GetOverview();
        Assert.Equal(0, overview.ActiveCount);
        Assert.Equal(1, overview.TotalCount);
        Assert.Equal(18, overview.TotalItemsIngested);
        Assert.Equal(3, overview.TotalPriceChanges);
        Assert.NotEmpty(overview.RecentEvents);
        Assert.Equal("WARN", overview.RecentEvents.First().Level);
    }

    [Fact]
    public void MarkSkipped_SetsSkippedStatusAndRecordsEvent()
    {
        var monitor = new ScraperTaskMonitor();

        monitor.MarkSkipped("SPACENET", "SpaceNet", "Disabled via config.");

        var snapshot = monitor.GetSnapshot("SPACENET");
        Assert.NotNull(snapshot);
        Assert.Equal(ScraperTaskStatus.Skipped, snapshot!.Status);
        Assert.False(snapshot.IsRunning);
        Assert.Equal("Disabled via config.", snapshot.StatusMessage);

        var overview = monitor.GetOverview();
        Assert.Contains(overview.RecentEvents, e => e.RetailerCode == "SPACENET" && e.Message == "Disabled via config.");
    }

    [Fact]
    public async Task ConcurrentUpdates_AreThreadSafeAndConsistent()
    {
        var monitor = new ScraperTaskMonitor();
        monitor.StartRun("TUNISIANET", "TunisiaNet", sessionId: 7);
        monitor.SetCategoriesDiscovered("TUNISIANET", 100, 100);

        var tasks = Enumerable.Range(0, 100).Select(i => Task.Run(() =>
        {
            var title = $"Category {i}";
            monitor.CategoryStarted("TUNISIANET", title);
            monitor.PageFetched("TUNISIANET", itemsParsed: 2);
            monitor.AddIngestionMetrics("TUNISIANET", ingested: 2, newCount: 1, updated: 1, priceChanges: 1);
            monitor.CategoryCompleted("TUNISIANET", title, succeeded: true);
        }));

        await Task.WhenAll(tasks);
        monitor.CompleteRun("TUNISIANET", ScraperTaskStatus.Completed);

        var snapshot = monitor.GetSnapshot("TUNISIANET")!;
        Assert.Equal(100, snapshot.CategoriesCompleted);
        Assert.Equal(0, snapshot.CategoriesFailed);
        Assert.Equal(0, snapshot.ActiveCategoriesCount);
        Assert.Equal(100, snapshot.PagesFetched);
        Assert.Equal(200, snapshot.ItemsDiscovered);
        Assert.Equal(200, snapshot.ItemsIngested);
        Assert.Equal(100, snapshot.ItemsNew);
        Assert.Equal(100, snapshot.ItemsUpdated);
        Assert.Equal(100, snapshot.PriceChanges);
        Assert.Equal(100.0, snapshot.ProgressPercentage);
    }

    [Fact]
    public void StartRun_ResetsPreviousRunCounters()
    {
        var monitor = new ScraperTaskMonitor();
        monitor.StartRun("MYTEK", "MyTek", sessionId: 1);
        monitor.SetCategoriesDiscovered("MYTEK", 5, 5);
        monitor.PageFetched("MYTEK", 10, wasEmptyPage: true);
        monitor.AddIngestionMetrics("MYTEK", 10, 4, 6, 2);
        monitor.CompleteRun("MYTEK", ScraperTaskStatus.Failed, "Boom");

        monitor.StartRun("MYTEK", "MyTek", sessionId: 2);
        var fresh = monitor.GetSnapshot("MYTEK")!;

        Assert.Equal(2, fresh.SessionId);
        Assert.Equal(ScraperTaskStatus.DiscoveringCategories, fresh.Status);
        Assert.Null(fresh.FinishedAtUtc);
        Assert.Null(fresh.LastError);
        Assert.Equal(0, fresh.TotalCategoriesToCrawl);
        Assert.Equal(0, fresh.PagesFetched);
        Assert.Equal(0, fresh.EmptyProductPages);
        Assert.Equal(0, fresh.ItemsIngested);
        Assert.Equal(0, fresh.PriceChanges);
    }
}

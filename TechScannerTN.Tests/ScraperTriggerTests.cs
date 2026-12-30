using Hi_Trade.Services;
using Hi_Trade.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Hi_Trade.Tests;

public class ScraperTriggerTests
{
    private sealed class FakeScraper : IWebScraper
    {
        private readonly Func<CancellationToken, Task<int>> _run;

        public string ProviderName { get; }

        public FakeScraper(string providerName, Func<CancellationToken, Task<int>> run)
        {
            ProviderName = providerName;
            _run = run;
        }

        public Task<IEnumerable<CategoryDto>> GetCategoriesAsync(CancellationToken ct = default) =>
            Task.FromResult<IEnumerable<CategoryDto>>(Array.Empty<CategoryDto>());

        public Task<int> ScrapeAsync(CancellationToken ct = default) => _run(ct);
    }

    [Fact]
    public async Task TriggerAll_StartsEnabledScrapersAndPreventsOverlap()
    {
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runCount = 0;

        var services = new ServiceCollection();
        services.AddSingleton<IWebScraper>(new FakeScraper("MyTek", async ct =>
        {
            Interlocked.Increment(ref runCount);
            started.TrySetResult();
            return await gate.Task.WaitAsync(ct);
        }));
        services.AddSingleton<IWebScraper>(new FakeScraper("SpaceNet", _ => Task.FromResult(0)));

        using var provider = services.BuildServiceProvider();
        var options = Options.Create(new ScraperOptions
        {
            StartupStaggerSeconds = 0,
            EnabledRetailers = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["MyTek"] = true,
                ["SpaceNet"] = false
            }
        });
        var monitor = new ScraperTaskMonitor();
        var hosted = new WebScraperHostedService(
            NullLogger<WebScraperHostedService>.Instance,
            provider,
            options,
            monitor);

        var first = hosted.TriggerAll();
        Assert.Equal(ScrapeTriggerOutcome.Started, first.Outcome);
        Assert.Equal(new[] { "MYTEK" }, first.TriggeredRetailers);
        Assert.True(hosted.IsRunInProgress);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var duplicate = hosted.TriggerAll();
        Assert.Equal(ScrapeTriggerOutcome.AlreadyRunning, duplicate.Outcome);
        Assert.Empty(duplicate.TriggeredRetailers);

        var duplicateSingle = hosted.TriggerRetailer("mytek");
        Assert.Equal(ScrapeTriggerOutcome.AlreadyRunning, duplicateSingle.Outcome);

        gate.SetResult(5);

        // Wait for background Task.Run to release the running lock.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (hosted.IsRunInProgress && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.False(hosted.IsRunInProgress);
        Assert.Equal(1, runCount);
    }

    [Fact]
    public void TriggerRetailer_ReturnsNotFound_ForUnknownRetailer()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWebScraper>(new FakeScraper("MyTek", _ => Task.FromResult(0)));

        using var provider = services.BuildServiceProvider();
        var hosted = new WebScraperHostedService(
            NullLogger<WebScraperHostedService>.Instance,
            provider,
            Options.Create(new ScraperOptions()),
            new ScraperTaskMonitor());

        var result = hosted.TriggerRetailer("NO_SUCH_STORE");
        Assert.Equal(ScrapeTriggerOutcome.NotFound, result.Outcome);
    }

    [Fact]
    public void TriggerAll_ReturnsNoEnabledScrapers_WhenAllDisabled()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWebScraper>(new FakeScraper("MyTek", _ => Task.FromResult(0)));

        using var provider = services.BuildServiceProvider();
        var options = Options.Create(new ScraperOptions
        {
            EnabledRetailers = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                ["MyTek"] = false
            }
        });
        var hosted = new WebScraperHostedService(
            NullLogger<WebScraperHostedService>.Instance,
            provider,
            options,
            new ScraperTaskMonitor());

        var result = hosted.TriggerAll();
        Assert.Equal(ScrapeTriggerOutcome.NoEnabledScrapers, result.Outcome);
    }
}

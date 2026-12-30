using Hi_Trade.Models.DTOs;
using Hi_Trade.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Generic;

namespace Hi_Trade.Controllers;

public sealed record TriggerScrapeResponse(
    bool Started,
    string Message,
    IReadOnlyList<string> TriggeredRetailers);

[ApiController]
[Route("api/admin/scrapers")]
[Authorize(Roles = "Admin")]
public class AdminScrapersController : ControllerBase
{
    private readonly IScraperTaskMonitor _monitor;
    private readonly IScraperTrigger _trigger;

    public AdminScrapersController(
        IScraperTaskMonitor monitor,
        IScraperTrigger trigger)
    {
        _monitor = monitor;
        _trigger = trigger;
    }

    /// <summary>
    /// Returns the current live snapshot of all scraper tasks and recent monitoring events.
    /// </summary>
    [HttpGet("live")]
    [ProducesResponseType<ScraperMonitorOverviewDto>(StatusCodes.Status200OK)]
    public ActionResult<ScraperMonitorOverviewDto> GetLiveStatus()
    {
        return Ok(_monitor.GetOverview());
    }

    /// <summary>
    /// Manually starts a scrape session for all enabled scrapers, or a specific retailer when retailerCode is provided.
    /// </summary>
    [HttpPost("run")]
    [ProducesResponseType<TriggerScrapeResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<TriggerScrapeResponse>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<TriggerScrapeResponse>(StatusCodes.Status409Conflict)]
    public ActionResult<TriggerScrapeResponse> TriggerScrape([FromQuery] string? retailerCode = null)
    {
        var result = string.IsNullOrWhiteSpace(retailerCode)
            ? _trigger.TriggerAll()
            : _trigger.TriggerRetailer(retailerCode);

        var response = new TriggerScrapeResponse(
            Started: result.Outcome == ScrapeTriggerOutcome.Started,
            Message: result.Message,
            TriggeredRetailers: result.TriggeredRetailers);

        return result.Outcome switch
        {
            ScrapeTriggerOutcome.Started => Accepted(response),
            ScrapeTriggerOutcome.NotFound => NotFound(response),
            ScrapeTriggerOutcome.AlreadyRunning or ScrapeTriggerOutcome.NoEnabledScrapers => Conflict(response),
            _ => BadRequest(response)
        };
    }
}

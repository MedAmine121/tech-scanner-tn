using Hi_Trade.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using System.Threading.Tasks;

namespace Hi_Trade.Hubs;

[Authorize(Roles = "Admin")]
public sealed class ScraperMonitorHub : Hub
{
    public const string HubPath = "/hubs/scraper-monitor";
    public const string StatusUpdatedEvent = "ScraperStatusUpdated";

    private readonly IScraperTaskMonitor _monitor;

    public ScraperMonitorHub(IScraperTaskMonitor monitor)
    {
        _monitor = monitor;
    }

    public override async Task OnConnectedAsync()
    {
        await Clients.Caller.SendAsync(StatusUpdatedEvent, _monitor.GetOverview());
        await base.OnConnectedAsync();
    }

    public Task RequestSnapshot()
    {
        return Clients.Caller.SendAsync(StatusUpdatedEvent, _monitor.GetOverview());
    }
}

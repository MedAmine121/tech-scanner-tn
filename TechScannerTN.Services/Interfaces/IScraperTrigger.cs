using System.Collections.Generic;

namespace Hi_Trade.Services.Interfaces;

public enum ScrapeTriggerOutcome
{
    Started,
    AlreadyRunning,
    NotFound,
    NoEnabledScrapers
}

public sealed record ScrapeTriggerResult(
    ScrapeTriggerOutcome Outcome,
    string Message,
    IReadOnlyList<string> TriggeredRetailers);

public interface IScraperTrigger
{
    bool IsRunInProgress { get; }
    ScrapeTriggerResult TriggerAll();
    ScrapeTriggerResult TriggerRetailer(string retailerCode);
}

namespace Apps.Salesforce.Cms.Polling.Models;

public class DateAndProcessedIdsMemory
{
    public DateTime LastInteractionDate { get; set; }
    public List<string> ProcessedIds { get; set; } = [];
}

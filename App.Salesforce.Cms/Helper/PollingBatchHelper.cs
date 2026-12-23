using Apps.Salesforce.Cms.Polling.Models;

namespace Apps.Salesforce.Cms.Helper;

public static class PollingBatchHelper
{
    private const int MaxBatchSize = 100;

    public static (List<T> Batch, DateAndProcessedIdsMemory Memory) TakeNextBatch<T>(
        this IEnumerable<T> items,
        DateAndProcessedIdsMemory memory,
        Func<T, DateTime> dateSelector,
        Func<T, string> idSelector)
    {
        var cursor = memory.LastInteractionDate.ToUniversalTime();

        var batch = items
            .Select(x => (Item: x, Id: idSelector(x), Date: dateSelector(x).ToUniversalTime()))
            .Where(x => x.Date > cursor || (x.Date == cursor && !memory.ProcessedIds.Contains(x.Id)))
            .OrderBy(x => x.Date)
            .Take(MaxBatchSize)
            .ToList();

        if (batch.Count == 0)
            return ([], memory);

        var newCursor = batch.Last().Date;
        var idsAtNewCursor = batch.Where(x => x.Date == newCursor).Select(x => x.Id);

        var newMemory = new DateAndProcessedIdsMemory
        {
            LastInteractionDate = newCursor,
            ProcessedIds = newCursor == cursor
                ? [.. memory.ProcessedIds, .. idsAtNewCursor]
                : [.. idsAtNewCursor]
        };

        return (batch.Select(x => x.Item).ToList(), newMemory);
    }
}
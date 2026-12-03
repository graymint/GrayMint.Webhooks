using GrayMint.Webhooks.Messages;
using GrayMint.Webhooks.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrayMint.Webhooks.Delivery;

// Removes the messages the host's retention has passed: delivered or given up that long ago, with their attempts. A
// pending message is never removed, however old: it is still to go. Its own job runs it every interval, apart from the
// delivery; hosts that run it at once remove each row once, as the statement that removes checks again what it removes.
internal sealed class WebhookRetention
{
    // the rows one statement removes: a statement's parameters, and how long it holds what it removes, stay small
    private const int BatchSize = 500;

    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly WebhookDeliveryOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WebhookRetention> _logger;

    public WebhookRetention(IServiceScopeFactory serviceScopeFactory, WebhookDeliveryOptions options,
        TimeProvider timeProvider, ILogger<WebhookRetention> logger)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    // Removes what the retention has passed; the messages removed. A batch that fails leaves the ones before it removed.
    public async Task<int> RemoveDue(CancellationToken cancellationToken)
    {
        if (_options.RetentionPeriod is not { } retentionPeriod)
            return 0;

        // a retention longer than the clock goes back keeps everything
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (retentionPeriod.Ticks >= now.Ticks - DateTime.MinValue.Ticks)
            return 0;

        var keptFrom = now - retentionPeriod;
        var removedCount = 0;

        // Each status of a message that is done, on the index of (Status, NextAttemptTime): a done message's next attempt was
        // due at or before it ended, so one that ended before the retention's start was due before it too, and the look reads
        // those alone, the oldest first.
        foreach (var status in new[] { WebhookMessageStatus.Succeeded, WebhookMessageStatus.Failed }) {
            while (true) {
                await using var scope = _serviceScopeFactory.CreateAsyncScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<WebhooksDbContext>();
                await using var session = await WebhookSession.Begin(dbContext,
                    scope.ServiceProvider.GetService<HostDatabase>(), isWrite: true, cancellationToken);

                var messageIds = await dbContext.Messages
                    .AsNoTracking()
                    .Where(x => x.Status == status && x.NextAttemptTime < keptFrom && x.CompletedTime < keptFrom)
                    .OrderBy(x => x.NextAttemptTime)
                    .ThenBy(x => x.MessageId)
                    .Select(x => x.MessageId)
                    .Take(BatchSize)
                    .ToArrayAsync(cancellationToken);

                if (messageIds.Length == 0)
                    break;

                // Checked again as it is removed: a message put back by hand since the look is pending, or ended again since,
                // and stays. Its attempts go with it, by the tables' cascade.
                removedCount += await dbContext.Messages
                    .Where(x => messageIds.Contains(x.MessageId) &&
                                x.Status != WebhookMessageStatus.Pending && x.CompletedTime < keptFrom)
                    .ExecuteDeleteAsync(cancellationToken);

                await session.Commit(cancellationToken);
                if (messageIds.Length < BatchSize)
                    break;
            }
        }

        if (removedCount > 0)
            _logger.LogInformation("Webhooks kept past their retention were removed. Removed: {RemovedCount}, KeptFrom: {KeptFrom:O}",
                removedCount, keptFrom);

        return removedCount;
    }
}

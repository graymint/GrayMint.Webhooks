using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GrayMint.Webhooks.Delivery;

// Runs the retention's removal on a loop of its own, apart from the delivery's loop, which never waits for it however much
// there is to remove: at the start, then an interval after each run ends. A run that fails is logged and the next one runs.
internal sealed class WebhookRetentionJob(
    WebhookRetention retention,
    IOptions<WebhookDeliveryOptions> options,
    ILogger<WebhookRetentionJob> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.RetentionPeriod is null)
            return;

        try {
            while (true) {
                try {
                    await retention.RemoveDue(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested) {
                    logger.LogError(ex, "The removal of the webhooks past their retention failed; it runs again after its interval.");
                }

                await Task.Delay(options.Value.RetentionInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // the host stops
        }
    }
}

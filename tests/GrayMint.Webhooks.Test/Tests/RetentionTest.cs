using GrayMint.Webhooks.Delivery;
using GrayMint.Webhooks.Messages;
using GrayMint.Webhooks.Test.Helper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMint.Webhooks.Test.Tests;

[TestClass]
public class RetentionTest : TestBase
{
    [TestMethod]
    [EveryDatabaseAndConnection]
    public async Task Retention_removes_what_ended_longer_ago_with_its_attempts_and_never_a_pending_one(
        TestDatabaseProvider provider, bool onHostConnection)
    {
        await using var host = await CreateTestWebhookHost(provider, options => {
            options.RetryDelays = [TimeSpan.FromDays(200)];
            options.RetentionPeriod = TimeSpan.FromDays(90);
        }, onHostConnection);
        await using var receiver = await StartTestReceiver();
        receiver.SetStatusCode("/down", 503);
        var delivered = await host.Queue(receiver.Url("/up"));
        var expired = await host.Queue(receiver.Url("/down"), lifetime: TimeSpan.FromMinutes(1));
        var waiting = await host.Queue(receiver.Url("/down"));
        var waitingWithAnEnd = await host.Queue(receiver.Url("/down"));
        host.Time.Advance(TimeSpan.FromMinutes(2));
        await host.Deliver();
        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(delivered.MessageId)).Status);
        Assert.AreEqual(WebhookMessageStatus.Failed, (await host.Get(expired.MessageId)).Status);
        Assert.AreEqual(WebhookMessageStatus.Pending, (await host.Get(waiting.MessageId)).Status);

        // a pending one with a time of an end, as no message has, and due long ago: its status alone keeps it
        await SetEndedAndDue(host, waitingWithAnEnd.MessageId, host.Time.GetUtcNow().UtcDateTime);

        // not while the retention lasts
        host.Time.Advance(TimeSpan.FromDays(90) - TimeSpan.FromSeconds(1));
        Assert.AreEqual(0, await RemoveDue(host));

        host.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(2, await RemoveDue(host));

        await using var dbContext = host.CreateDbContext();
        var kept = (await dbContext.Messages.Select(x => x.Uid).ToArrayAsync(TestCt)).Select(WebhookIds.FormatMessageId).ToArray();
        Assert.AreSequenceEqual([waiting.MessageId, waitingWithAnEnd.MessageId], kept, SequenceOrder.InAnyOrder,
            "the pending ones stay, older than the retention as they are");
        Assert.AreEqual(2, await dbContext.Attempts.CountAsync(TestCt), "the attempts went with their messages");
    }

    // The removal's statement checks again what it removes: a message put back by hand after its look, and given up again
    // before the statement, ended inside the retention, and stays.
    [TestMethod]
    [EveryDatabaseAndConnection]
    public async Task Retention_keeps_a_message_that_ended_again_since_its_look(TestDatabaseProvider provider, bool onHostConnection)
    {
        await using var host = await CreateTestWebhookHost(provider, options => {
            options.RetryDelays = [];
            options.RetentionPeriod = TimeSpan.FromDays(90);
        }, onHostConnection);
        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 503;
        var failed = await host.Queue(receiver.Url("/webhooks"));
        await host.Deliver();
        Assert.AreEqual(WebhookMessageStatus.Failed, (await host.Get(failed.MessageId)).Status);
        host.Time.Advance(TimeSpan.FromDays(91));

        var isEndedAgain = false;
        host.Commands.BeforeCommand = async command => {
            if (isEndedAgain || !command.CommandText.Contains("DELETE ", StringComparison.Ordinal))
                return;

            isEndedAgain = true;
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<WebhookMessageService>()
                .Retry(TestWebhookHost.SubscriberId, failed.MessageId, TestCt);

            await host.Deliver();
        };

        var removedCount = await RemoveDue(host);

        Assert.IsTrue(isEndedAgain, "the message was put back and given up again between the look and the removal");
        Assert.AreEqual(0, removedCount);
        var endedAgain = await host.Get(failed.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Failed, endedAgain.Status);
        Assert.HasCount(2, await host.GetAttempts(failed.MessageId));
    }

    [TestMethod]
    [EveryDatabase]
    public async Task No_retention_removes_nothing_and_one_longer_than_the_clock_neither(TestDatabaseProvider provider)
    {
        foreach (var retentionPeriod in new TimeSpan?[] { null, TimeSpan.MaxValue }) {
            await using var host = await CreateTestWebhookHost(provider, options => options.RetentionPeriod = retentionPeriod);
            await using var receiver = await StartTestReceiver();
            var delivered = await host.Queue(receiver.Url("/webhooks"));
            await host.Deliver();
            host.Time.Advance(TimeSpan.FromDays(3650));

            Assert.AreEqual(0, await RemoveDue(host));
            Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(delivered.MessageId)).Status);
        }
    }

    private async Task SetEndedAndDue(TestWebhookHost host, string messageId, DateTime time)
    {
        var uid = Guid.ParseExact(messageId["msg_".Length..], "N");
        await using var dbContext = host.CreateDbContext();
        await dbContext.Messages.Where(x => x.Uid == uid).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.CompletedTime, time)
            .SetProperty(x => x.NextAttemptTime, time), TestCt);
    }

    private Task<int> RemoveDue(TestWebhookHost host)
    {
        return host.Services.GetRequiredService<WebhookRetention>().RemoveDue(TestCt);
    }
}

using GrayMint.Webhooks.Messages;
using GrayMint.Webhooks.Test.Helper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMint.Webhooks.Test.Tests;

[TestClass]
public class SendNowTest : TestBase
{
    [TestMethod]
    [EveryDatabaseAndConnection]
    public async Task SendNow_puts_back_the_failed_and_makes_the_waiting_due_and_leaves_the_rest(TestDatabaseProvider provider,
        bool onHostConnection)
    {
        await using var host = await CreateTestWebhookHost(provider, options => options.RetryDelays = [TimeSpan.FromHours(1)],
            onHostConnection);
        await using var receiver = await StartTestReceiver();
        receiver.SetStatusCode("/down", 503);
        host.Subscribers.Set("shop-2");

        // given up after their two attempts were refused: one of a lifetime, one of none, and another subscriber's
        var failed = await host.Queue(receiver.Url("/down"), lifetime: TimeSpan.FromDays(3));
        var failedOfNoLifetime = await host.Queue(receiver.Url("/down"));
        var othersFailed = await host.Queue(receiver.Url("/down"), lifetime: TimeSpan.FromDays(3), subscriberId: "shop-2");
        await host.Deliver();
        host.Time.Advance(TimeSpan.FromHours(1));
        await host.Deliver();

        // waiting for a second attempt an hour away, as another subscriber's; and one delivered
        var waiting = await host.Queue(receiver.Url("/down"));
        var othersWaiting = await host.Queue(receiver.Url("/down"), subscriberId: "shop-2");
        var delivered = await host.Queue(receiver.Url("/up"));
        await host.Deliver();
        var now = host.Time.GetUtcNow().UtcDateTime;
        Assert.AreEqual(WebhookMessageStatus.Failed, (await host.Get(failed.MessageId)).Status);
        Assert.AreEqual(WebhookMessageStatus.Failed, (await host.Get(failedOfNoLifetime.MessageId)).Status);
        Assert.AreEqual(WebhookMessageStatus.Failed, (await host.Get(othersFailed.MessageId, "shop-2")).Status);
        Assert.AreEqual(WebhookMessageStatus.Pending, (await host.Get(waiting.MessageId)).Status);
        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(delivered.MessageId)).Status);

        var result = await SendNow(host, TestWebhookHost.SubscriberId);

        Assert.AreEqual(2, result.PutBackCount);
        Assert.AreEqual(1, result.MadeDueCount);
        var putBack = await host.Get(failed.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Pending, putBack.Status);
        Assert.AreEqual(0, putBack.AttemptCount);
        AssertTime(now, putBack.NextAttemptTime);
        AssertTime(now + TimeSpan.FromDays(3), putBack.ExpirationTime);
        Assert.IsNull(putBack.CompletedTime);
        Assert.HasCount(2, await host.GetAttempts(failed.MessageId), "its history stays");
        var putBackOfNoLifetime = await host.Get(failedOfNoLifetime.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Pending, putBackOfNoLifetime.Status);
        Assert.IsNull(putBackOfNoLifetime.ExpirationTime);
        var madeDue = await host.Get(waiting.MessageId);
        Assert.AreEqual(1, madeDue.AttemptCount, "the attempts it had left stay");
        AssertTime(now, madeDue.NextAttemptTime);
        Assert.AreEqual(WebhookMessageStatus.Failed, (await host.Get(othersFailed.MessageId, "shop-2")).Status,
            "another subscriber's failed one, of the same lifetime, stays");
        AssertTime(now + TimeSpan.FromHours(1), (await host.Get(othersWaiting.MessageId, "shop-2")).NextAttemptTime);
        var stillDelivered = await host.Get(delivered.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Succeeded, stillDelivered.Status);
        Assert.AreEqual(1, stillDelivered.AttemptCount);

        // they go at once, before the hour of their schedule; the other subscriber's wait for theirs
        receiver.SetStatusCode("/down", 200);
        await host.Deliver();

        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(failed.MessageId)).Status);
        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(failedOfNoLifetime.MessageId)).Status);
        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(waiting.MessageId)).Status);
        Assert.AreEqual(WebhookMessageStatus.Pending, (await host.Get(othersWaiting.MessageId, "shop-2")).Status);
        Assert.AreEqual(WebhookMessageStatus.Failed, (await host.Get(othersFailed.MessageId, "shop-2")).Status);
    }

    [TestMethod]
    [EveryDatabaseAndConnection]
    public async Task SendNow_leaves_a_pending_message_a_delivery_holds(TestDatabaseProvider provider, bool onHostConnection)
    {
        await using var host = await CreateTestWebhookHost(provider, options => options.RetryDelays = [TimeSpan.FromHours(1)],
            onHostConnection);
        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 503;
        var waiting = await host.Queue(receiver.Url("/webhooks"));
        await host.Deliver();
        var now = host.Time.GetUtcNow().UtcDateTime;
        await Hold(host, now + TimeSpan.FromMinutes(1));

        var result = await SendNow(host, TestWebhookHost.SubscriberId);

        Assert.AreEqual(0, result.MadeDueCount);
        AssertTime(now + TimeSpan.FromHours(1), (await host.Get(waiting.MessageId)).NextAttemptTime);
    }

    [TestMethod]
    [EveryDatabaseAndConnection]
    public async Task SendNow_keeps_a_subjects_order(TestDatabaseProvider provider, bool onHostConnection)
    {
        await using var host = await CreateTestWebhookHost(provider, options => options.RetryDelays = [TimeSpan.FromHours(1)],
            onHostConnection);
        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 503;
        await host.Queue(receiver.Url("/first"), subject: "order-1001");
        await host.Deliver();
        var second = await host.Queue(receiver.Url("/second"), subject: "order-1001");
        await host.Deliver();
        Assert.AreEqual(0, (await host.Get(second.MessageId)).AttemptCount, "it waits behind the first");

        receiver.StatusCode = 200;
        var result = await SendNow(host, TestWebhookHost.SubscriberId);
        await host.Deliver();
        await host.Deliver();

        Assert.AreEqual(1, result.MadeDueCount, "the second was due already, behind the first");
        Assert.AreSequenceEqual(["/first", "/first", "/second"], receiver.Requests.Select(x => x.Path).ToArray());
    }

    // A put-back message has been tried, and goes as a retry: a new message's first attempt goes before it, so a subscriber's
    // many put back at once take no other's turn.
    [TestMethod]
    [EveryDatabaseAndConnection]
    public async Task Put_back_message_goes_after_a_new_messages_first_attempt(TestDatabaseProvider provider, bool onHostConnection)
    {
        await using var host = await CreateTestWebhookHost(provider, options => {
            options.RetryDelays = [];
            options.BatchSize = 1;
            options.MaxConcurrentDeliveries = 1;
        }, onHostConnection);
        await using var receiver = await StartTestReceiver();
        host.Subscribers.Set("shop-2");
        receiver.SetStatusCode("/put-back", 503);
        await host.Queue(receiver.Url("/put-back"));
        await host.Deliver();

        receiver.SetStatusCode("/put-back", 200);
        await SendNow(host, TestWebhookHost.SubscriberId);
        await host.Queue(receiver.Url("/new"), subscriberId: "shop-2");
        await host.Deliver();

        Assert.AreSequenceEqual(["/put-back", "/new", "/put-back"], receiver.Requests.Select(x => x.Path).ToArray());
    }

    // One given up before any request, its lifetime over, has no attempt either: put back, it still waits behind a new one.
    [TestMethod]
    [EveryDatabaseAndConnection]
    public async Task Put_back_message_given_up_before_any_request_goes_after_a_new_messages_first_attempt(
        TestDatabaseProvider provider, bool onHostConnection)
    {
        await using var host = await CreateTestWebhookHost(provider, options => {
            options.BatchSize = 1;
            options.MaxConcurrentDeliveries = 1;
        }, onHostConnection);
        await using var receiver = await StartTestReceiver();
        host.Subscribers.Set("shop-2");
        var expired = await host.Queue(receiver.Url("/put-back"), lifetime: TimeSpan.FromMinutes(1));
        host.Time.Advance(TimeSpan.FromMinutes(2));
        await host.Deliver();
        var givenUp = await host.Get(expired.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Failed, givenUp.Status);
        Assert.IsNull(givenUp.LastAttemptTime, "given up with no request");
        Assert.IsEmpty(receiver.Requests);

        await SendNow(host, TestWebhookHost.SubscriberId);
        await host.Queue(receiver.Url("/new"), subscriberId: "shop-2");
        await host.Deliver();

        Assert.AreSequenceEqual(["/new", "/put-back"], receiver.Requests.Select(x => x.Path).ToArray());
    }

    // SQL Server compares a text as if the spaces at its end were not there: an id that ends in one names no subscriber.
    [TestMethod]
    [EveryDatabase]
    public async Task SendNow_of_an_id_that_ends_in_white_space_moves_nothing(TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider, options => options.RetryDelays = [TimeSpan.FromHours(1)]);
        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 503;
        var failed = await host.Queue(receiver.Url("/webhooks"));
        await host.Deliver();
        host.Time.Advance(TimeSpan.FromHours(1));
        await host.Deliver();
        var waiting = await host.Queue(receiver.Url("/webhooks"));
        await host.Deliver();
        var waitingBefore = await host.Get(waiting.MessageId);

        var result = await SendNow(host, TestWebhookHost.SubscriberId + " ");

        Assert.AreEqual(0, result.PutBackCount + result.MadeDueCount);
        Assert.AreEqual(WebhookMessageStatus.Failed, (await host.Get(failed.MessageId)).Status);
        AssertTime(waitingBefore.NextAttemptTime ?? throw new AssertFailedException("It waits."),
            (await host.Get(waiting.MessageId)).NextAttemptTime);
    }

    private async Task<WebhookSendNowResult> SendNow(TestWebhookHost host, string subscriberId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WebhookMessageService>().SendNow(subscriberId, TestCt);
    }

    // a delivery's hold on every message, as its claim writes it, by a delivery that is elsewhere
    private async Task Hold(TestWebhookHost host, DateTime lockedUntil)
    {
        await using var dbContext = host.CreateDbContext();
        await dbContext.Messages.ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.LockToken, Guid.NewGuid())
            .SetProperty(x => x.LockedUntil, lockedUntil), TestCt);
    }

    // a database keeps a time less finely than the clock gives it
    private static void AssertTime(DateTime expected, DateTime? actual)
    {
        Assert.IsNotNull(actual);
        Assert.IsLessThan(TimeSpan.FromMilliseconds(1), (expected - actual.Value).Duration(), $"Expected {expected:O}, got {actual:O}.");
    }
}

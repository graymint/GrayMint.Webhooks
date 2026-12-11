using GrayMint.Webhooks.Delivery;
using GrayMint.Webhooks.Messages;
using GrayMint.Webhooks.Test.Helper;
using Microsoft.Extensions.Logging;

namespace GrayMint.Webhooks.Test.Tests;

// The schedule a host sets, past the specification's list: attempts at an interval, a most, the failures a host must hear
// of, and a host that gives no message up.
[TestClass]
public class ScheduleTest : TestBase
{
    private static void AssertTime(DateTime expected, DateTime? actual)
    {
        Assert.IsNotNull(actual);
        Assert.IsLessThan(TimeSpan.FromMilliseconds(1), (expected - actual.Value).Duration(), $"Expected {expected:O}, got {actual:O}.");
    }

    private static int CountErrors(TestWebhookHost host)
    {
        return host.Log.Entries.Count(x => x.Level == LogLevel.Error);
    }

    // a schedule without end, which gives no message up: an attempt every minute, its failures heard of
    private static void Endless(WebhookDeliveryOptions options)
    {
        options.RetryDelays = [];
        options.RetryInterval = TimeSpan.FromMinutes(1);
        options.UndeliveredErrorInterval = TimeSpan.FromDays(1);
    }

    [TestMethod]
    [EveryDatabase]
    public async Task Message_is_tried_at_the_interval_after_its_list_until_its_most_attempts(TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider, options => {
            options.RetryDelays = [TimeSpan.FromSeconds(5)];
            options.RetryInterval = TimeSpan.FromHours(12);
            options.MaxAttempts = 4;
        });

        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 503;
        var message = await host.Queue(receiver.Url("/webhooks"));

        await host.Deliver();
        AssertTime(host.Time.GetUtcNow().UtcDateTime + TimeSpan.FromSeconds(5), (await host.Get(message.MessageId)).NextAttemptTime);

        // the list's one wait, and then the interval's
        host.Time.Advance(TimeSpan.FromSeconds(5));
        await host.Deliver();
        AssertTime(host.Time.GetUtcNow().UtcDateTime + TimeSpan.FromHours(12), (await host.Get(message.MessageId)).NextAttemptTime);

        host.Time.Advance(TimeSpan.FromHours(12) - TimeSpan.FromSeconds(1));
        await host.Deliver();
        Assert.HasCount(2, receiver.Requests, "not before the interval is over");

        host.Time.Advance(TimeSpan.FromSeconds(1));
        await host.Deliver();
        host.Time.Advance(TimeSpan.FromHours(12));
        await host.Deliver();

        var givenUp = await host.Get(message.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Failed, givenUp.Status, "given up after its fourth attempt");
        Assert.AreEqual(4, givenUp.AttemptCount);
        Assert.IsNull(givenUp.NextAttemptTime);

        host.Time.Advance(TimeSpan.FromHours(12));
        await host.Deliver();
        Assert.HasCount(4, receiver.Requests);
        Assert.AreEqual(0, CountErrors(host), "a subscriber's receiver is the subscriber's to keep up: warnings alone");
    }

    // With no most, the attempts go on at the interval for good; the first failure is an error, and then the first of
    // each further day since the message was queued, every other one a warning.
    [TestMethod]
    [EveryDatabase]
    public async Task Message_with_no_most_is_tried_for_good_and_its_failures_are_errors_once_a_day(
        TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider, options => {
            options.RetryDelays = [];
            options.RetryInterval = TimeSpan.FromHours(1);
            options.UndeliveredErrorInterval = TimeSpan.FromDays(1);
        });

        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 503;
        var message = await host.Queue(receiver.Url("/webhooks"));

        await host.Deliver();
        Assert.AreEqual(1, CountErrors(host), "the first failure tells at once");

        for (var hour = 1; hour <= 50; hour++) {
            host.Time.Advance(TimeSpan.FromHours(1));
            await host.Deliver();
            Assert.AreEqual(hour < 24 ? 1 : hour < 48 ? 2 : 3, CountErrors(host), $"hour {hour}");
        }

        var waiting = await host.Get(message.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Pending, waiting.Status);
        Assert.AreEqual(51, waiting.AttemptCount);
        Assert.AreEqual(48, host.Log.Entries.Count(x => x.Level == LogLevel.Warning && x.Message.Contains("A webhook's attempt failed.")),
            "the other failures");
        Assert.IsTrue(host.Log.Entries.Where(x => x.Level == LogLevel.Error)
            .All(x => x.Message.Contains($"SubscriberId: {TestWebhookHost.SubscriberId}")), "an error names its subscriber");

        receiver.StatusCode = 200;
        host.Time.Advance(TimeSpan.FromHours(1));
        await host.Deliver();
        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(message.MessageId)).Status);
    }

    [TestMethod]
    [EveryDatabase]
    public async Task Message_given_up_is_an_error_for_a_host_that_must_hear_of_it(TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider, options => {
            options.RetryDelays = [];
            options.UndeliveredErrorInterval = TimeSpan.FromDays(1);
        });

        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 410;
        await host.Queue(receiver.Url("/webhooks"));

        await host.Deliver();

        var error = host.Log.Entries.Single(x => x.Level == LogLevel.Error);
        Assert.Contains("A webhook was given up.", error.Message);
        Assert.Contains($"SubscriberId: {TestWebhookHost.SubscriberId}", error.Message);
    }

    // A receiver's 410, an address that is refused, and a subscriber the host doesn't find now: each an attempt that
    // fails and waits under a schedule without end; and the message goes once the cause is gone.
    [TestMethod]
    [EveryDatabase]
    public async Task Schedule_without_end_keeps_a_message_a_receiver_answered_gone(TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider, Endless);
        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 410;
        var message = await host.Queue(receiver.Url("/webhooks"));

        await host.Deliver();

        var waiting = await host.Get(message.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Pending, waiting.Status);
        Assert.AreEqual("The receiver answered 410 (Gone).", waiting.LastError);
        Assert.AreEqual(1, CountErrors(host));

        receiver.StatusCode = 200;
        host.Time.Advance(TimeSpan.FromMinutes(1));
        await host.Deliver();
        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(message.MessageId)).Status);
    }

    [TestMethod]
    [EveryDatabase]
    public async Task Schedule_without_end_keeps_a_message_whose_subscriber_it_does_not_find_now(
        TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider, Endless);
        await using var receiver = await StartTestReceiver();
        var message = await host.Queue(receiver.Url("/webhooks"));
        host.Subscribers.Remove(TestWebhookHost.SubscriberId);

        await host.Deliver();

        var waiting = await host.Get(message.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Pending, waiting.Status);
        Assert.AreEqual(1, waiting.AttemptCount);
        Assert.AreEqual("The host has no subscriber for the message now; the message waits.", waiting.LastError);
        Assert.IsEmpty(receiver.Requests);
        Assert.AreEqual(1, CountErrors(host));

        host.Subscribers.Set(TestWebhookHost.SubscriberId);
        host.Time.Advance(TimeSpan.FromMinutes(1));
        await host.Deliver();
        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(message.MessageId)).Status);
        Assert.HasCount(1, receiver.Requests);
    }

    [TestMethod]
    [EveryDatabase]
    public async Task Schedule_without_end_keeps_a_message_whose_address_is_refused(TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider, options => {
            Endless(options);
            options.AllowInsecureTargets = false;
        });

        var message = await host.Queue(new Uri("http://example.com/webhooks"));

        await host.Deliver();

        var waiting = await host.Get(message.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Pending, waiting.Status);
        Assert.AreEqual(1, waiting.AttemptCount);
        Assert.AreEqual("The address is not https.", waiting.LastError);
    }
}

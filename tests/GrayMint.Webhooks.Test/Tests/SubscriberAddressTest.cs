using GrayMint.Webhooks.Delivery;
using GrayMint.Webhooks.Messages;
using GrayMint.Webhooks.Test.Helper;

namespace GrayMint.Webhooks.Test.Tests;

// A subscriber's address now, for a host whose subscribers' addresses are its own settings: it takes the place of the one
// a message was queued with, and a message queued with none goes only there.
[TestClass]
public class SubscriberAddressTest : TestBase
{
    private static void SetAddress(TestWebhookHost host, Uri? url)
    {
        host.Subscribers.Set(TestWebhookHost.SubscriberId,
            new WebhookSubscriber { SigningSecrets = [TestSubscribers.Secret], Url = url });
    }

    [TestMethod]
    [EveryDatabaseAndConnection]
    public async Task Message_goes_where_its_subscriber_says_now(TestDatabaseProvider provider, bool onHostConnection)
    {
        await using var host = await CreateTestWebhookHost(provider, onHostConnection: onHostConnection);
        await using var receiver = await StartTestReceiver();
        var queuedThere = await host.Queue(receiver.Url("/old"), subject: "1");
        var queuedWithNone = await host.Queue(url: null, subject: "2");
        Assert.IsNull(queuedWithNone.Url);
        SetAddress(host, receiver.Url("/new"));

        await host.Deliver();

        Assert.AreSequenceEqual(["/new", "/new"], receiver.Requests.Select(x => x.Path).ToArray());
        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(queuedThere.MessageId)).Status);
        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(queuedWithNone.MessageId)).Status);
        Assert.AreEqual(receiver.Url("/old"), (await host.Get(queuedThere.MessageId)).Url, "the message keeps what it was queued with");
    }

    // With no address of its own and none from its subscriber, a message's attempt fails, and it waits for the next:
    // the host's setting may give one by then.
    [TestMethod]
    [EveryDatabase]
    public async Task Message_with_no_address_from_either_fails_its_attempt_and_waits(TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider);
        await using var receiver = await StartTestReceiver();
        var message = await host.Queue(url: null);

        await host.Deliver();

        var waiting = await host.Get(message.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Pending, waiting.Status);
        Assert.AreEqual(1, waiting.AttemptCount);
        Assert.AreEqual("The message has no address, and its subscriber gives none.", waiting.LastError);

        SetAddress(host, receiver.Url("/events"));
        host.Time.Advance(TimeSpan.FromSeconds(5));
        await host.Deliver();
        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(message.MessageId)).Status);
    }

    // A subscriber's address that the guard refuses fails the attempt and leaves the message waiting, as the host may
    // change it by the next one; a queued address it refuses gives the message up, as nothing changes it.
    [TestMethod]
    [EveryDatabase]
    public async Task Subscriber_address_the_guard_refuses_fails_the_attempt_and_the_message_waits(TestDatabaseProvider provider)
    {
        await using var host = await CreateTestWebhookHost(provider, options => options.AllowInsecureTargets = false);
        var message = await host.Queue(url: null);
        SetAddress(host, new Uri("http://example.com/events"));

        await host.Deliver();

        var waiting = await host.Get(message.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Pending, waiting.Status);
        Assert.AreEqual("The address is not https.", waiting.LastError);

        var queued = await host.Queue(new Uri("http://example.com/events"), subject: "queued");
        SetAddress(host, null);
        await host.Deliver();
        Assert.AreEqual(WebhookMessageStatus.Failed, (await host.Get(queued.MessageId)).Status);
    }
}

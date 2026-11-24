using System.Net;
using GrayMint.Webhooks.Delivery;
using GrayMint.Webhooks.Test.Helper;

namespace GrayMint.Webhooks.Test;

// Every test class derives from it. A test takes its cancellation token here, once: the host and receiver it makes
// through these methods keep the token and pass it on, so a test method names it only where it calls the module directly.
public abstract class TestBase
{
    public required TestContext TestContext { get; set; }

    protected CancellationToken TestCt => TestContext.CancellationToken;

    protected Task<TestWebhookHost> CreateTestWebhookHost(TestDatabaseProvider provider,
        Action<WebhookDeliveryOptions>? configureDelivery = null, bool onHostConnection = false, bool delivers = true)
    {
        return TestWebhookHost.Create(provider, configureDelivery, onHostConnection, delivers, TestCt);
    }

    // only a name: a setup of the test's choice makes the database
    protected TestWebhookHost CreateEmptyTestWebhookHost(TestDatabaseProvider provider, bool onHostConnection = false,
        bool delivers = true)
    {
        return TestWebhookHost.CreateEmpty(provider, onHostConnection, delivers, TestCt);
    }

    protected Task<TestReceiver> StartTestReceiver()
    {
        return TestReceiver.Start(TestCt);
    }

    // on one address of this machine alone, as 127.0.0.1 or ::1
    protected Task<TestReceiver> StartTestReceiver(IPAddress address)
    {
        return TestReceiver.Start(address, TestCt);
    }
}

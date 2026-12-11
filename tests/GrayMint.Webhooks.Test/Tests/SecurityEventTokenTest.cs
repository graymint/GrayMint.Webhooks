using System.Security.Cryptography;
using System.Text.Json;
using GrayMint.Webhooks.Delivery;
using GrayMint.Webhooks.Messages;
using GrayMint.Webhooks.Test.Helper;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GrayMint.Webhooks.Test.Tests;

// A subscriber that takes its messages as Security Event Tokens (RFC 8417) pushed as RFC 8935 says: the body a JWT signed
// with the host's own key, which the receiver checks by the host's public key, and taken with 202 alone.
[TestClass]
public class SecurityEventTokenTest : TestBase
{
    private const string Issuer = "https://id.example.com/";
    private const string Audience = "shop";
    private const string EventPayload = """{"sub":"1001","events":{"urn:example:order-paid":{"sequence":1}}}""";

    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "key-1" };

    private WebhookSubscriber CreateSubscriber()
    {
        return new WebhookSubscriber {
            SecurityEventToken = new WebhookSecurityEventToken {
                SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
                Issuer = Issuer,
                Audience = Audience
            }
        };
    }

    private async Task<TestWebhookHost> CreateHost(TestDatabaseProvider provider, bool onHostConnection = false)
    {
        var host = await CreateTestWebhookHost(provider, onHostConnection: onHostConnection);
        host.Subscribers.Set(TestWebhookHost.SubscriberId, CreateSubscriber());
        return host;
    }

    // what the receiver checks: the host's public key, the issuer, the audience and the SET's own type
    private async Task<JsonWebToken> Validate(string body)
    {
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(body, new TokenValidationParameters {
            ValidIssuer = Issuer,
            ValidAudience = Audience,
            ValidTypes = ["secevent+jwt"],
            ValidateLifetime = false,
            RequireExpirationTime = false,
            IssuerSigningKey = new RsaSecurityKey(_key.Rsa.ExportParameters(false)) { KeyId = _key.KeyId }
        });

        Assert.IsTrue(result.IsValid, result.Exception?.Message);
        return (JsonWebToken)result.SecurityToken;
    }

    [TestMethod]
    [EveryDatabaseAndConnection]
    public async Task Message_goes_as_a_token_signed_with_the_hosts_key(TestDatabaseProvider provider, bool onHostConnection)
    {
        await using var host = await CreateHost(provider, onHostConnection);
        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 202;
        var message = await host.Queue(receiver.Url("/events"), payload: EventPayload);
        host.Time.Advance(TimeSpan.FromSeconds(3));

        await host.Deliver();

        var request = receiver.Requests.Single();
        Assert.AreEqual("application/secevent+jwt", request.Headers["Content-Type"]);
        Assert.AreEqual("application/json", request.Headers["Accept"]);
        Assert.IsFalse(request.Headers.Keys.Any(x => x.StartsWith("webhook-", StringComparison.OrdinalIgnoreCase)),
            "the token says its id and time itself, signed");

        var token = await Validate(request.Body);
        Assert.AreEqual("key-1", token.Kid);
        using var payload = JsonDocument.Parse(Base64UrlEncoder.Decode(token.EncodedPayload));
        Assert.AreSequenceEqual(["aud", "events", "iat", "iss", "jti", "sub"],
            payload.RootElement.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal).ToArray(),
            "the message's claims and the token's own, and no lifetime");

        Assert.AreEqual(message.MessageId, token.Id);
        Assert.AreEqual(host.Time.GetUtcNow().ToUnixTimeSeconds(), payload.RootElement.GetProperty("iat").GetInt64());
        Assert.AreEqual("1001", token.Subject);
        Assert.AreEqual(1, payload.RootElement.GetProperty("events").GetProperty("urn:example:order-paid")
            .GetProperty("sequence").GetInt32());

        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(message.MessageId)).Status);
    }

    // Another answer of success takes no token, as a page that answers every address with 200 would take a message
    // nobody read. Each attempt is signed anew, at its time, with the message's one id.
    [TestMethod]
    [EveryDatabase]
    public async Task Token_is_taken_with_202_alone_and_signed_anew_at_each_attempt(TestDatabaseProvider provider)
    {
        await using var host = await CreateHost(provider);
        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 200;
        var message = await host.Queue(receiver.Url("/events"), payload: EventPayload);

        await host.Deliver();

        var failed = await host.Get(message.MessageId);
        Assert.AreEqual(WebhookMessageStatus.Pending, failed.Status);
        Assert.AreEqual("The receiver answered 200 (OK). A Security Event Token is taken with 202 alone.", failed.LastError);

        receiver.StatusCode = 202;
        host.Time.Advance(TimeSpan.FromSeconds(5));
        await host.Deliver();

        Assert.AreEqual(WebhookMessageStatus.Succeeded, (await host.Get(message.MessageId)).Status);
        var tokens = await Task.WhenAll(receiver.Requests.Select(x => Validate(x.Body)));
        Assert.AreEqual(tokens[0].Id, tokens[1].Id);
        Assert.AreEqual(tokens[0].IssuedAt + TimeSpan.FromSeconds(5), tokens[1].IssuedAt);
    }

    // What no attempt can send as a token fails the attempt, as a host's bad setting does, and sends nothing: a payload
    // that is no object, one that names a claim of the token's own, and a subscriber signed both ways.
    [TestMethod]
    [EveryDatabase]
    public async Task Message_that_cannot_go_as_a_token_fails_its_attempt(TestDatabaseProvider provider)
    {
        await using var host = await CreateHost(provider);
        await using var receiver = await StartTestReceiver();
        receiver.StatusCode = 202;
        var cases = new Dictionary<string, string> {
            ["[1]"] = "A message that goes as a token has a JSON object as its payload.",
            ["not json"] = "A message that goes as a token has a JSON object as its payload.",
            ["""{"jti":"mine"}"""] = "A message that goes as a token names no jti in its payload: the token's own.",
            ["""{"iss":"https://other.example.com/"}"""] = "A message that goes as a token names no iss in its payload: the token's own.",
            ["""{"exp":4102444800}"""] = "A message that goes as a token names no exp in its payload: the token's own."
        };

        foreach (var (payload, error) in cases) {
            var message = await host.Queue(receiver.Url("/events"), payload: payload, subject: payload);
            await host.Deliver();

            var failed = await host.Get(message.MessageId);
            Assert.AreEqual(WebhookMessageStatus.Pending, failed.Status, payload);
            Assert.AreEqual(error, failed.LastError, payload);
        }

        host.Subscribers.Set(TestWebhookHost.SubscriberId, new WebhookSubscriber {
            SigningSecrets = [TestSubscribers.Secret],
            SecurityEventToken = CreateSubscriber().SecurityEventToken
        });

        var both = await host.Queue(receiver.Url("/events"), payload: EventPayload, subject: "both");
        await host.Deliver();
        Assert.AreEqual("A subscriber's messages are signed one way: by its secrets, or as Security Event Tokens.",
            (await host.Get(both.MessageId)).LastError);

        // a key that is not asymmetric, which only holders of the secret could check; a token naming no issuer; and an
        // Accept of the subscriber's in the place of the request's own
        var subscribers = new Dictionary<string, WebhookSubscriber> {
            ["A Security Event Token is signed with an asymmetric key, and the subscriber gives none."] = new() {
                SecurityEventToken = new WebhookSecurityEventToken {
                    SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(new byte[32]), SecurityAlgorithms.HmacSha256),
                    Issuer = Issuer,
                    Audience = Audience
                }
            },
            ["A Security Event Token names its issuer and its audience."] = new() {
                SecurityEventToken = new WebhookSecurityEventToken {
                    SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
                    Issuer = " ",
                    Audience = Audience
                }
            },
            ["A subscriber's header can't be Accept, which a Security Event Token's request sets."] = new() {
                SecurityEventToken = CreateSubscriber().SecurityEventToken,
                Headers = new Dictionary<string, string> { ["Accept"] = "text/html" }
            }
        };

        foreach (var (error, subscriber) in subscribers) {
            host.Subscribers.Set(TestWebhookHost.SubscriberId, subscriber);
            var message = await host.Queue(receiver.Url("/events"), payload: EventPayload, subject: error);
            await host.Deliver();
            Assert.AreEqual(error, (await host.Get(message.MessageId)).LastError);
        }

        Assert.IsEmpty(receiver.Requests, "nothing goes unsigned, or signed in a way the receiver can't check");
    }
}

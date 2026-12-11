using System.Collections.ObjectModel;

namespace GrayMint.Webhooks.Delivery;

/// <summary>What a subscriber's message is sent with: how it is signed, where it goes now, and its own headers.</summary>
public sealed class WebhookSubscriber
{
    /// <summary>
    /// The secrets a message is signed with as the Standard Webhooks specification says, the current one first. Each
    /// gives a signature, so a receiver that still holds the old secret keeps verifying while it changes. A secret is
    /// base64, with <c>whsec_</c> before it or not, as the specification has it and its libraries read it; a host whose
    /// secret is plain text gives the base64 of its bytes. A subscriber has at least one, or a
    /// <see cref="SecurityEventToken"/> in their place: a message never goes unsigned.
    /// </summary>
    public IReadOnlyList<string> SigningSecrets { get; init; } = [];

    /// <summary>
    /// The subscriber takes its messages as Security Event Tokens signed with the host's own key, in place of the
    /// secrets' signature; or null.
    /// </summary>
    public WebhookSecurityEventToken? SecurityEventToken { get; init; }

    /// <summary>
    /// Where the subscriber takes its messages now, or null. When set, a message goes here in place of the address it
    /// was queued with, as for a host whose subscribers' addresses are its own settings; a message queued with no
    /// address goes only here. It is judged as a queued address is, at each attempt.
    /// </summary>
    public Uri? Url { get; init; }

    /// <summary>
    /// Headers sent with the message, such as an <c>Authorization</c> the subscriber asked for. The module's own
    /// headers can't be among them.
    /// </summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = ReadOnlyDictionary<string, string>.Empty;
}

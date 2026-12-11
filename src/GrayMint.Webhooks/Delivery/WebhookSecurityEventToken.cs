using Microsoft.IdentityModel.Tokens;

namespace GrayMint.Webhooks.Delivery;

/// <summary>
/// How a subscriber takes its messages as Security Event Tokens (RFC 8417), pushed as RFC 8935 says, in place of the
/// Standard Webhooks signature: the request's body is a JWT signed with the host's own key, which the receiver checks by
/// the keys the host publishes, as it checks the host's other tokens, with no secret shared. The token's payload is the
/// message's payload, a JSON object, with <c>iss</c>, <c>aud</c>, <c>iat</c> (the attempt's time) and <c>jti</c> (the
/// message's id, the same on every attempt) added; it is signed anew at each attempt. The receiver takes it with 202
/// alone.
/// </summary>
public sealed class WebhookSecurityEventToken
{
    /// <summary>
    /// The key the token is signed with, the one in use now: an asymmetric key whose public part the host publishes,
    /// such as the one it signs its own tokens with. Asked for at each attempt, so a key that changed counts from the
    /// next one.
    /// </summary>
    public required SigningCredentials SigningCredentials { get; init; }

    /// <summary>The token's issuer (<c>iss</c>), as the receiver checks it.</summary>
    public required string Issuer { get; init; }

    /// <summary>The token's audience (<c>aud</c>): the receiver, as it checks it.</summary>
    public required string Audience { get; init; }
}

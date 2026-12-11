using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GrayMint.Webhooks.Delivery;

// A message as a Security Event Token (RFC 8417), the body of an RFC 8935 push: a JWT of the SET's own type, whose
// payload is the message's with the claims the module owns added, signed at the attempt's time with an asymmetric key.
internal static class WebhookEventTokens
{
    public const string TokenType = "secevent+jwt";
    public const string MediaType = "application/secevent+jwt";

    // The claims the module sets or keeps out, which the message's payload can't name: an issuer, audience, time or id of
    // the host's own would be a token the receiver can't trust as this one; and a lifetime would let it pass for one of
    // the host's access or ID tokens, signed by the same key, where a validator skips its type.
    private static readonly HashSet<string> OwnClaims = [
        JwtRegisteredClaimNames.Iss, JwtRegisteredClaimNames.Aud, JwtRegisteredClaimNames.Iat, JwtRegisteredClaimNames.Jti,
        JwtRegisteredClaimNames.Exp, JwtRegisteredClaimNames.Nbf
    ];

    public static string Create(WebhookSecurityEventToken token, string messageId, DateTimeOffset attemptTime,
        string payload)
    {
        // Checked as the request is made, not trusted from the types: with no credentials the handler would make a token
        // with no signature, and a shared key one that only holders of the secret can check.
        if (token.SigningCredentials?.Key is not AsymmetricSecurityKey)
            throw new FormatException("A Security Event Token is signed with an asymmetric key, and the subscriber gives none.");

        if (string.IsNullOrWhiteSpace(token.Issuer) || string.IsNullOrWhiteSpace(token.Audience))
            throw new FormatException("A Security Event Token names its issuer and its audience.");

        Dictionary<string, object> claims;
        try {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException("A message that goes as a token has a JSON object as its payload.");

            claims = document.RootElement.EnumerateObject()
                .ToDictionary(x => x.Name, x => (object)x.Value.Clone(), StringComparer.Ordinal);
        }
        catch (JsonException) {
            // with no inner exception: the attempt's error is the innermost one's words, and these say it
            throw new FormatException("A message that goes as a token has a JSON object as its payload.");
        }

        if (claims.Keys.FirstOrDefault(OwnClaims.Contains) is { } ownClaim)
            throw new FormatException($"A message that goes as a token names no {ownClaim} in its payload: the token's own.");

        claims[JwtRegisteredClaimNames.Jti] = messageId;

        // No lifetime of the handler's making: an event tells of a moment, and the receiver judges its age by iat.
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor {
            TokenType = TokenType,
            Issuer = token.Issuer,
            Audience = token.Audience,
            IssuedAt = attemptTime.UtcDateTime,
            SigningCredentials = token.SigningCredentials,
            Claims = claims
        });
    }
}

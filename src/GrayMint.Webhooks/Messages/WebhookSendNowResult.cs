namespace GrayMint.Webhooks.Messages;

/// <summary>What <see cref="WebhookMessageService.SendNow"/> did to a subscriber's messages.</summary>
public sealed class WebhookSendNowResult
{
    /// <summary>The failed messages put back: each due now, with all its attempts ahead of it.</summary>
    public required int PutBackCount { get; init; }

    /// <summary>The pending messages that waited for a later attempt and are due now, with the attempts they had left.</summary>
    public required int MadeDueCount { get; init; }
}

namespace GrayMint.Webhooks.Delivery;

// A message's attempts as the host's options lay them out: the wait after each failed one, where they end, and which
// failed one is said as an error. Counted by the attempts since the message was queued or put back by hand, so a
// message put back starts its schedule again, as its attempt count does.
internal sealed class WebhookSchedule(WebhookDeliveryOptions options)
{
    public bool IsUndeliveredError => options.UndeliveredErrorInterval != null;

    // The wait after the failed attempt of this number (1 for the first) before the next one, or null when there is no
    // next one: the last of the list without an interval after it, or the most attempts the host allows.
    public TimeSpan? GetRetryWait(int attemptCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptCount, 1);
        if (attemptCount >= options.MaxAttempts)
            return null;

        return attemptCount <= options.RetryDelays.Count
            ? options.RetryDelays[attemptCount - 1]
            : options.RetryInterval;
    }

    // Whether a failed attempt is one to say as an error: the first of the message's, which tells at once that a
    // receiver is away, and then the first in each further interval of the clock since the message was queued, so a
    // receiver that stays away is told again without an error at every attempt.
    public bool IsErrorDue(int attemptCount, DateTime createdTime, DateTime? lastAttemptTime, DateTime attemptTime)
    {
        if (options.UndeliveredErrorInterval is not { } interval)
            return false;

        if (attemptCount <= 1 || lastAttemptTime == null)
            return true;

        return (attemptTime - createdTime).Ticks / interval.Ticks > (lastAttemptTime.Value - createdTime).Ticks / interval.Ticks;
    }
}

namespace GrayMint.Webhooks.Delivery;

/// <summary>How a host delivers.</summary>
public sealed class WebhookDeliveryOptions
{
    /// <summary>
    /// How often the host looks for due messages. A message queued in this host goes sooner; the look is for the
    /// retries, and for what another host queued.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long one attempt may take, from the address lookup to the receiver's status line.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(15);

    // How long a message's turn has to get to its request, with its claim and the host's lookup of the subscriber:
    // a turn that takes longer makes no request, and the message waits. No option of a host's: the tests shorten it.
    internal TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The wait after each of the first failed attempts, so one more attempt than there are waits; a message whose last
    /// one fails is given up, unless <see cref="RetryInterval"/> goes on after them. The default is the schedule the
    /// Standard Webhooks specification suggests: eight attempts over some 28 hours.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; set; } = [
        TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2),
        TimeSpan.FromHours(5), TimeSpan.FromHours(10), TimeSpan.FromHours(10)
    ];

    /// <summary>
    /// The wait after each failed attempt past <see cref="RetryDelays"/>, or null. When set, a message is tried again at
    /// this interval until <see cref="MaxAttempts"/> are made; with no most, the schedule has no end, for a host whose
    /// receivers must get every message, such as its own services: only its delivery ends a message then, or its own
    /// lifetime. A receiver's 410, an address that is refused, a message with no address and a subscriber the host
    /// doesn't find now each make a failed attempt that waits for the next one, as any other failure does. Such a
    /// schedule takes <see cref="UndeliveredErrorInterval"/>. Null: a message whose last attempt of
    /// <see cref="RetryDelays"/> fails is given up.
    /// </summary>
    public TimeSpan? RetryInterval { get; set; }

    /// <summary>
    /// The most attempts a message is given, counted since it was queued or put back by hand, or null for as many as
    /// the schedule has: a message whose last one fails is given up. A message's own lifetime still ends it sooner.
    /// </summary>
    public int? MaxAttempts { get; set; }

    /// <summary>
    /// When set, a message that doesn't get through is the host's error: a failed attempt is logged as an error when it
    /// is the message's first, and then once in each such interval since the message was queued, its other failed
    /// attempts staying warnings; and a message given up is logged as an error. Null: all of them are warnings, as a
    /// subscriber's receiver is the subscriber's to keep up. A schedule without end needs it: a message tried for good
    /// would otherwise hide a receiver that is gone.
    /// </summary>
    public TimeSpan? UndeliveredErrorInterval { get; set; }

    // A schedule without end gives no message up: only its delivery, or its own lifetime, ends it.
    internal bool IsEndless => RetryInterval != null && MaxAttempts == null;

    /// <summary>
    /// How long a message is kept once it was delivered or given up; then a host that delivers removes it, with its
    /// attempts. Null keeps every message for good. A pending message is never removed, however old: it is still to go.
    /// </summary>
    public TimeSpan? RetentionPeriod { get; set; }

    // How often a host removes what its retention has passed, on a job of its own. No option of a host's.
    internal TimeSpan RetentionInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The most attempts under way at once in this host.</summary>
    public int MaxConcurrentDeliveries { get; set; } = 8;

    /// <summary>The most due messages one look takes; it looks again at once while there are more.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>The <c>User-Agent</c> of every request.</summary>
    public string UserAgent { get; set; } = "GrayMint.Webhooks";

    /// <summary>
    /// Messages also go by http, and to this machine and private networks: for development and tests, and for a host
    /// whose subscribers' addresses are its own settings, which it checks itself. Where a subscriber gives its own
    /// address, it could aim a message at the host's own machine or network with it.
    /// </summary>
    public bool AllowInsecureTargets { get; set; }

    internal void Validate()
    {
        if (PollInterval <= TimeSpan.Zero)
            throw new ArgumentException("The poll interval is above zero.", nameof(PollInterval));

        if (AttemptTimeout <= TimeSpan.Zero)
            throw new ArgumentException("An attempt's timeout is above zero.", nameof(AttemptTimeout));

        ArgumentNullException.ThrowIfNull(RetryDelays);
        if (RetryDelays.Any(x => x < TimeSpan.Zero))
            throw new ArgumentException("A wait before a retry is not below zero.", nameof(RetryDelays));

        if (RetryInterval <= TimeSpan.Zero)
            throw new ArgumentException("A retry interval is above zero, or none.", nameof(RetryInterval));

        if (MaxAttempts < 1)
            throw new ArgumentException("A message is given at least one attempt, or no most.", nameof(MaxAttempts));

        if (UndeliveredErrorInterval <= TimeSpan.Zero)
            throw new ArgumentException("An undelivered error's interval is above zero, or none.",
                nameof(UndeliveredErrorInterval));

        // the one way a schedule without end doesn't hide a receiver that is gone
        if (IsEndless && UndeliveredErrorInterval == null)
            throw new ArgumentException(
                "A schedule without end has an undelivered error's interval, or a receiver that is gone is never heard of.",
                nameof(UndeliveredErrorInterval));

        if (RetentionPeriod <= TimeSpan.Zero)
            throw new ArgumentException("A retention is above zero, or none.", nameof(RetentionPeriod));

        if (MaxConcurrentDeliveries < 1)
            throw new ArgumentException("At least one attempt runs at a time.", nameof(MaxConcurrentDeliveries));

        if (BatchSize < 1)
            throw new ArgumentException("A look takes at least one message.", nameof(BatchSize));

        // as a request would refuse it, at every attempt
        using var request = new HttpRequestMessage();
        if (string.IsNullOrWhiteSpace(UserAgent) || !request.Headers.UserAgent.TryParseAdd(UserAgent))
            throw new ArgumentException($"The user agent can't be a User-Agent header: '{UserAgent}'.", nameof(UserAgent));
    }
}

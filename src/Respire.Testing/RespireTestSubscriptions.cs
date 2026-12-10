using Respire.Serialization;

namespace Respire.Testing;

/// <summary>
/// Creates <see cref="RespireSubscription"/> and <see cref="RespireMessage"/> values for unit tests
/// that stub <see cref="IRespireClient"/> with a mocking library.
/// </summary>
/// <remarks>
/// A subscription created here has no client or connection: it yields the supplied messages and
/// then ends, and disposing it ends enumeration and completes <see cref="RespireSubscription.Completion"/>
/// with <see cref="RespireSubscriptionEndReason.Disposed"/>. It does not raise
/// <see cref="RespireSubscription.DeliveryGap"/> and never drops messages. To test real
/// SUBSCRIBE and PUBLISH behavior, use <see cref="RespireFakeServer"/> instead.
/// </remarks>
public static class RespireTestSubscriptions
{
    /// <summary>Creates a channel subscription that yields <paramref name="messages"/>.</summary>
    /// <param name="messages">The messages the subscription yields, in order.</param>
    /// <param name="targets">The channels reported by <see cref="RespireSubscription.Targets"/>.</param>
    public static RespireSubscription Create(IAsyncEnumerable<RespireMessage> messages, params RespireChannel[] targets)
        => Create(messages, RespireSubscriptionKind.Channel, targets);

    /// <summary>Creates a subscription of the given kind that yields <paramref name="messages"/>.</summary>
    /// <param name="messages">The messages the subscription yields, in order.</param>
    /// <param name="kind">The value reported by <see cref="RespireSubscription.Kind"/>.</param>
    /// <param name="targets">The channels or patterns reported by <see cref="RespireSubscription.Targets"/>.</param>
    public static RespireSubscription Create(
        IAsyncEnumerable<RespireMessage> messages,
        RespireSubscriptionKind kind,
        params RespireChannel[] targets)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(targets);

        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }

        if (targets.Length == 0)
        {
            throw new ArgumentException("A subscription needs at least one channel or pattern.", nameof(targets));
        }

        return new RespireSubscription(messages, kind, (RespireChannel[])targets.Clone());
    }

    /// <summary>Creates a channel subscription that yields <paramref name="messages"/>.</summary>
    /// <param name="messages">The messages the subscription yields, in order.</param>
    /// <param name="targets">The channels reported by <see cref="RespireSubscription.Targets"/>.</param>
    public static RespireSubscription Create(IEnumerable<RespireMessage> messages, params RespireChannel[] targets)
        => Create(messages, RespireSubscriptionKind.Channel, targets);

    /// <summary>Creates a subscription of the given kind that yields <paramref name="messages"/>.</summary>
    /// <param name="messages">The messages the subscription yields, in order.</param>
    /// <param name="kind">The value reported by <see cref="RespireSubscription.Kind"/>.</param>
    /// <param name="targets">The channels or patterns reported by <see cref="RespireSubscription.Targets"/>.</param>
    public static RespireSubscription Create(
        IEnumerable<RespireMessage> messages,
        RespireSubscriptionKind kind,
        params RespireChannel[] targets)
    {
        ArgumentNullException.ThrowIfNull(messages);

        return Create(ToAsync(messages), kind, targets);
    }

    /// <summary>Creates a published message with a UTF-8 text payload.</summary>
    /// <param name="channel">The channel the message was published to.</param>
    /// <param name="payload">The message text.</param>
    /// <param name="pattern">The matching pattern, for a pattern subscription; otherwise null.</param>
    /// <param name="serializer">The serializer used by <see cref="RespireMessage.As{T}"/>; defaults to <see cref="RespireSerializer.Default"/>.</param>
    public static RespireMessage Message(
        RespireChannel channel,
        string payload,
        RespireChannel? pattern = null,
        IRespireSerializer? serializer = null)
    {
        ArgumentNullException.ThrowIfNull(payload);

        return Message(channel, System.Text.Encoding.UTF8.GetBytes(payload), pattern, serializer);
    }

    /// <summary>Creates a published message with a binary payload.</summary>
    /// <param name="channel">The channel the message was published to.</param>
    /// <param name="payload">The message bytes. The message keeps a copy.</param>
    /// <param name="pattern">The matching pattern, for a pattern subscription; otherwise null.</param>
    /// <param name="serializer">The serializer used by <see cref="RespireMessage.As{T}"/>; defaults to <see cref="RespireSerializer.Default"/>.</param>
    public static RespireMessage Message(
        RespireChannel channel,
        ReadOnlyMemory<byte> payload,
        RespireChannel? pattern = null,
        IRespireSerializer? serializer = null)
        => new(channel, pattern, payload.ToArray(), serializer ?? RespireSerializer.Default);

    /// <summary>Creates a delivery-gap marker.</summary>
    /// <param name="gap">The gap the marker reports.</param>
    public static RespireMessage Gap(RespireSubscriptionGap gap)
    {
        ArgumentNullException.ThrowIfNull(gap);

        return new RespireMessage(gap);
    }

    private static async IAsyncEnumerable<RespireMessage> ToAsync(IEnumerable<RespireMessage> messages)
    {
        foreach (var message in messages)
        {
            yield return message;
        }

        // Keeps this an async iterator without an await in the loop (avoids CS1998).
        await Task.CompletedTask.ConfigureAwait(false);
    }
}

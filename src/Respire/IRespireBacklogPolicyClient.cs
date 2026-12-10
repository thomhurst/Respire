namespace Respire;

/// <summary>
/// Optional capability that returns a client view with its own <see cref="RespireBacklogPolicy"/>.
/// </summary>
/// <remarks>
/// <see cref="RespireClient"/> and every view it returns implement this interface. Call
/// <see cref="RespireBacklogPolicyExtensions.WithBacklogPolicy(IRespireClient, RespireBacklogPolicy)"/>
/// on an <see cref="IRespireClient"/>, or check for the capability explicitly:
/// <c>if (redis is IRespireBacklogPolicyClient views)</c>. A decorator of <see cref="IRespireClient"/>
/// that should support backlog policy views must implement this interface and forward to the wrapped client.
/// </remarks>
public interface IRespireBacklogPolicyClient
{
    /// <summary>
    /// Returns a view that applies <paramref name="policy"/> instead of
    /// <see cref="RespireOptions.BacklogPolicy"/> while command connections recover.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Use <see cref="RespireBacklogPolicy.FailFast"/> for commands that should fail at once with
    /// <see cref="RespireConnectionException"/> while the client is disconnected, for example a cache
    /// read that falls back to the database. Use <see cref="RespireBacklogPolicy.Queue"/> to let some
    /// commands wait on a client configured to fail fast.
    /// </para>
    /// <para>
    /// The view shares this client's connections, backlog capacity, key prefix, read routing and retry
    /// policy. Batches and transactions created from the view use its policy. A fail-fast command does
    /// not wait behind commands that other views have queued. Configured command retries still apply,
    /// so a retry policy that retries connection failures can delay the failure.
    /// </para>
    /// <para>
    /// When this client already applies <paramref name="policy"/>, <see cref="RespireClient"/> returns
    /// the same instance, and disposing it has the same effect as disposing this client. Disposing a
    /// new view is a no-op.
    /// </para>
    /// </remarks>
    /// <param name="policy">The backlog policy for commands sent through the view.</param>
    /// <returns>A client view that applies <paramref name="policy"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="policy"/> is not a defined policy.</exception>
    IRespireClient WithBacklogPolicy(RespireBacklogPolicy policy);
}

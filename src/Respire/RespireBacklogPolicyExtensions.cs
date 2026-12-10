namespace Respire;

/// <summary>Backlog policy views for <see cref="IRespireClient"/>.</summary>
public static class RespireBacklogPolicyExtensions
{
    /// <summary>
    /// Returns a view that applies <paramref name="policy"/> instead of
    /// <see cref="RespireOptions.BacklogPolicy"/> while command connections recover.
    /// </summary>
    /// <remarks>
    /// Forwards to <see cref="IRespireBacklogPolicyClient.WithBacklogPolicy(RespireBacklogPolicy)"/>,
    /// which describes the view. <see cref="RespireClient"/> and its views support it; a custom
    /// implementation or decorator supports it only when it implements <see cref="IRespireBacklogPolicyClient"/>.
    /// </remarks>
    /// <param name="client">The client to view.</param>
    /// <param name="policy">The backlog policy for commands sent through the view.</param>
    /// <returns>A client view that applies <paramref name="policy"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="policy"/> is not a defined policy.</exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="client"/> does not implement <see cref="IRespireBacklogPolicyClient"/>.
    /// </exception>
    public static IRespireClient WithBacklogPolicy(this IRespireClient client, RespireBacklogPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(client);

        if (client is IRespireBacklogPolicyClient views)
        {
            return views.WithBacklogPolicy(policy);
        }

        throw new NotSupportedException(
            $"{client.GetType().FullName} does not implement {nameof(IRespireBacklogPolicyClient)}, so it does not support backlog policy views.");
    }
}

namespace Respire.SignalR;

/// <summary>Settings for the SignalR backplane. The registered Respire client is shared and remains owned by DI.</summary>
public sealed class RespireSignalROptions
{
    /// <summary>Literal bytes prepended to Microsoft's hub channel names. Match Redis Configuration.ChannelPrefix during migration.</summary>
    public string ChannelPrefix
    {
        get; set;
    } = "";

    /// <summary>Uses SSUBSCRIBE/SPUBLISH. All participating servers must use this mode; Microsoft Redis servers cannot participate.</summary>
    public bool UseShardedPubSub
    {
        get; set;
    }

    /// <summary>Maximum buffered messages per channel. Overflow drops the oldest message and reports a delivery gap.</summary>
    public int SubscriptionBufferSize
    {
        get; set;
    } = 1024;

    /// <summary>Maximum broadcast, group and user messages waiting for one connection whose client is not keeping up. Must be positive.</summary>
    /// <remarks>Defaults to 1024. <see cref="AbortSlowConnections"/> decides what happens to a connection that exceeds it.</remarks>
    public int MaxPendingMessagesPerConnection
    {
        get; set;
    } = 1024;

    /// <summary>Closes a connection that exceeds <see cref="MaxPendingMessagesPerConnection"/>, so that its client can reconnect and reload its state.</summary>
    /// <remarks>
    /// Defaults to <see langword="true"/>. When <see langword="false"/>, the channel waits for the connection instead. Other
    /// recipients on this server then wait too, and can lose messages when <see cref="SubscriptionBufferSize"/> overflows.
    /// </remarks>
    public bool AbortSlowConnections
    {
        get; set;
    } = true;

    /// <summary>Maximum time to await a remote group acknowledgement. Must be positive and at most 4,294,967,294 milliseconds.</summary>
    public TimeSpan GroupAckTimeout
    {
        get; set;
    } = TimeSpan.FromSeconds(30);

    /// <summary>Maximum lifetime of forwarded client-result state on the receiving server. Must be positive and no greater than the timer limit.</summary>
    /// <remarks>Defaults to 30 seconds. Expiry releases state even if the originating server cancels or disappears. It does not cancel the client handler.</remarks>
    public TimeSpan RemoteClientResultTimeout
    {
        get; set;
    } = TimeSpan.FromSeconds(30);

    // Presence timing; only tests change these. The lease lasts three renewal intervals.
    internal TimeSpan PresenceRenewInterval
    {
        get; set;
    } = TimeSpan.FromSeconds(10);

    internal TimeSpan PresenceRefreshInterval
    {
        get; set;
    } = TimeSpan.FromMinutes(10);

    internal static bool IsValidGroupAckTimeout(TimeSpan timeout)
    {
        return timeout > TimeSpan.Zero && timeout <= TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    }
}

namespace Respire.Internal;

internal sealed partial class ClientCore
{
    /// <summary>Whether the primary or Cluster route has connected at least once.</summary>
    internal bool HasConnectedInitially
        => Cluster is { } cluster ? cluster.HasConnectedInitially
            : Sentinel is { } sentinel ? sentinel.Current is not null
            : _multiplexer.IsInitialized;

    private InitialConnectionState InitialConnection
        => Cluster?.InitialConnection ?? Sentinel?.InitialConnection ?? _multiplexer.InitialConnection;

    internal void AdmitInitialDispatch(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Disposed, typeof(RespireClient));
        cancellationToken.ThrowIfCancellationRequested();
        var state = InitialConnection;

        if (state.TryClaimFirstAttempt())
        {
            return;
        }

        state.Retry(RetryInitialConnectionAsync);

        // An attempt can publish between the caller's check and this one.
        if (!HasConnectedInitially)
        {
            throw CreateInitialConnectionFailure(state.LastError);
        }
    }

    /// <summary>Makes the shared attempt for a split command. Each part reports the outcome itself.</summary>
    internal async ValueTask PrepareInitialFanOutAsync(CancellationToken cancellationToken)
    {
        if (Disposed || cancellationToken.IsCancellationRequested || !InitialConnection.TryClaimFirstAttempt())
        {
            return;
        }

        try
        {
            await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The parts now fail fast with this failure as their cause, or observe the
            // caller's cancellation, and publish it through their own owners.
        }
    }

    internal RespireConnectionException CreateInitialConnectionFailure(Exception? lastError)
    {
        const string Message = "The client has not connected yet and its backlog policy is FailFast. "
            + "A connection attempt is running in the background.";
        // Sentinel, Cluster and replica reads can dial several candidates, so no one endpoint owns the rejection.
        var endpoint = Cluster is null && Sentinel is null && Options.ReplicaEndpoints.Count == 0
            ? _multiplexer.ActiveConnectionEndpoint : (RespireEndpoint?)null;
        return lastError is null
            ? new RespireConnectionException(Message) { Endpoint = endpoint, HasAmbiguousEndpoint = endpoint is null }
            : new RespireConnectionException(Message + " Inspect the inner exception for the last failed attempt.", lastError)
            { Endpoint = endpoint, HasAmbiguousEndpoint = endpoint is null };
    }

    private async Task RetryInitialConnectionAsync()
    {
        try
        {
            await EnsureConnectedAsync(_lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (!Disposed)
            {
                var endpoint = (error as RespireException)?.Endpoint
                    ?? (Cluster is null && Sentinel is null ? _multiplexer.ActiveConnectionEndpoint : (RespireEndpoint?)null);
                RespireTelemetry.RecordError(error, internallyHandled: true, endpoint: endpoint);
            }
        }
    }
}

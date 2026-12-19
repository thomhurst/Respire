namespace Respire.Internal;

// Shared observation boundary, not a response owner. Batch and transaction operations
// keep their own dispatch, conversion and cleanup; their pending retains publication rights.
internal abstract class DeferredOperation(string operation)
{
    // Pooled batch ops reassign the name when they are reused.
    public string Operation
    {
        get;
        private protected set;
    } = operation;

    public abstract bool IsCompleted
    {
        get;
    }

    public abstract Exception? Error
    {
        get;
    }

    public virtual bool IsAborted => false;

    public abstract void Fail(Exception error);

    // Closes a succeeded, retry-free operation without touching failure attribution.
    // Returns false when ReportError must still run.
    public abstract bool TryCloseSucceeded();

    public abstract bool ReportError();

    // A succeeded operation never reads its endpoint or attempts again.
    private bool Succeeded => IsCompleted && !IsAborted && Error is null;

    public abstract void AllowErrorInspection();

    public abstract RespireTelemetry.ErrorObservation Observation
    {
        get;
    }

    internal static void SetAttempts<TOperation>(List<TOperation> operations, int attempts)
        where TOperation : DeferredOperation
    {
        foreach (var operation in operations)
        {
            operation.Observation.SetAttempts(attempts);
        }
    }

    // Call only after the route's final cleanup. Capture shared selection/transaction
    // history before closing the first pending, since it also lends the dispatch owner.
    // Batch-level routing records its endpoint on the first operation's owner. Every queued
    // command ran (or would have run) on that same connection, so share it with operations
    // that did not record their own before their failures are published.
    internal static void ShareEndpoint<TOperation>(List<TOperation> operations, RespireTelemetry.ErrorObservation source)
        where TOperation : DeferredOperation
    {
        if (source.Endpoint is not { } endpoint)
        {
            return;
        }

        foreach (var operation in operations)
        {
            if (!operation.Succeeded && operation.Observation.Endpoint is null)
            {
                operation.Observation.UseEndpoint(endpoint);
            }
        }
    }

    internal static int ReportErrors<TOperation>(List<TOperation> operations, int? sharedAttempts = null)
        where TOperation : DeferredOperation
    {
        var failureCount = 0;

        foreach (var operation in operations)
        {
            if (operation.TryCloseSucceeded())
            {
                continue;
            }

            if (sharedAttempts is { } attempts)
            {
                operation.Observation.SetAttempts(attempts);
            }

            if (operation.ReportError())
            {
                failureCount++;
            }
        }

        return failureCount;
    }
}

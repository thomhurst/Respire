using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class AsyncLifecycleCancellationTests
{
    // CancelAsync runs registered callbacks on the thread pool, and the parallel unit suite can starve
    // the pool for several seconds. Every wait below is for progress, not for an expected timeout, so a
    // generous budget costs nothing when the test passes.
    private static readonly TimeSpan ProgressTimeout = TimeSpan.FromSeconds(60);

    [Test]
    public async Task CleanupDisposalYieldsWhileCancellationCallbackRuns()
    {
        await using var queue = new CoordinationCleanupQueue();
        var attemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposalReturned = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = queue.EnqueueAsync(async token =>
        {
            // Callbacks run in reverse registration order. Start the delay first, so its cancellation
            // cannot resume this method and dispose the registration before the callback runs.
            var delay = Task.Delay(Timeout.InfiniteTimeSpan, token);
            using var registration = token.Register(() =>
            {
                callbackStarted.TrySetResult();
                releaseCallback.Task.GetAwaiter().GetResult();
            });
            attemptStarted.TrySetResult();
            await delay;
            return CleanupAttemptResult.Succeeded;
        }, null, TimeSpan.FromMinutes(1), TimeSpan.Zero, TimeSpan.Zero, _ =>
        {
        });

        await attemptStarted.Task.WaitAsync(ProgressTimeout);

        // A dedicated thread starts disposal without waiting for a pool thread. If DisposeAsync ran the
        // cancellation callback synchronously, this thread would block in the callback and never publish
        // the disposal task.
        var invokeDisposal = new Thread(() => disposalReturned.TrySetResult(queue.DisposeAsync().AsTask()))
        {
            IsBackground = true,
            Name = nameof(CleanupDisposalYieldsWhileCancellationCallbackRuns),
        };

        invokeDisposal.Start();

        try
        {
            await callbackStarted.Task.WaitAsync(ProgressTimeout);
            var disposal = await disposalReturned.Task.WaitAsync(ProgressTimeout);
            await Assert.That(disposal.IsCompleted).IsFalse();
            releaseCallback.TrySetResult();
            await disposal.WaitAsync(ProgressTimeout);
            await Assert.That(await cleanup.WaitAsync(ProgressTimeout)).IsFalse();
        }
        finally
        {
            releaseCallback.TrySetResult();
            var disposal = await disposalReturned.Task.WaitAsync(ProgressTimeout);
            await disposal.WaitAsync(ProgressTimeout);
        }
    }
}

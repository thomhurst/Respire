using System.Threading.Tasks.Sources;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class DeferredValueTaskSourceCoreTests
{
    private static readonly AsyncLocal<string?> Flowed = new();

    private const ValueTaskSourceOnCompletedFlags BothFlags =
        ValueTaskSourceOnCompletedFlags.FlowExecutionContext | ValueTaskSourceOnCompletedFlags.UseSchedulingContext;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PostedContinuationRunsInCallerExecutionContext(bool runAsynchronously)
    {
        var holder = new Holder();
        var observed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Task.Run(() => Register(holder, observed));
        await Task.Run(() =>
        {
            Flowed.Value = "completer";

            if (holder.Core.PublishResult(42))
            {
                holder.Core.InvokeContinuation(runAsynchronously);
            }
        });

        await Assert.That(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo("caller");
    }

    [Test]
    public async Task LateRegistrationOnPostedContextRunsInCallerExecutionContext()
    {
        var holder = new Holder();
        var observed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Task.Run(() =>
        {
            Flowed.Value = "completer";
            _ = holder.Core.PublishResult(42);
        });
        await Task.Run(() => Register(holder, observed));

        await Assert.That(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo("caller");
    }

    private static void Register(Holder holder, TaskCompletionSource<string?> observed)
    {
        Flowed.Value = "caller";
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new NonFlowingContext());

        try
        {
            holder.Core.OnCompleted(static state => ((TaskCompletionSource<string?>)state!).TrySetResult(Flowed.Value),
                observed, holder.Core.Version, BothFlags);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private sealed class Holder
    {
        public DeferredValueTaskSourceCore<int> Core;
    }

    // Queues callbacks without flowing the posting thread's execution context, which
    // SynchronizationContext.Post implementations are allowed to do.
    private sealed class NonFlowingContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) =>
            ThreadPool.UnsafeQueueUserWorkItem(static work => work.Callback(work.State), (Callback: d, State: state),
                preferLocal: false);
    }
}

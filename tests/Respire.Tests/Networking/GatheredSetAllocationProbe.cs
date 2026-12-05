using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Respire.Commands;

namespace Respire.Tests.Networking;

internal static class GatheredSetAllocationProbe
{
    private const string ProbeRuntime = "RESPIRE_GATHERED_SET_ALLOCATION_PROBE_RUNTIME";

    internal static Task RunAsync()
    {
        var start = AsyncFlushSignalTests.CreateProbeStartInfo(Environment.ProcessPath,
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"), typeof(GatheredSetAllocationProbe).Assembly.Location);
        start.Environment[ProbeRuntime] = Environment.Version.ToString();
        return AsyncFlushSignalTests.RunProbeAsync(start, TimeSpan.FromSeconds(30));
    }

    internal static int? RunIfRequested()
    {
        string? expectedRuntime = Environment.GetEnvironmentVariable(ProbeRuntime);

        if (expectedRuntime is null)
        {
            return null;
        }

        try
        {
            if (expectedRuntime != Environment.Version.ToString())
            {
                throw new InvalidOperationException(
                    $"Response barrier probe expected runtime {expectedRuntime}, got {Environment.Version}.");
            }

            MeasureResponseBarriers();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void MeasureResponseBarriers()
    {
        const int count = 128;
        var responses = Enumerable.Range(0, count).Select(_ => new BarrierResponse()).ToArray();
        var leases = new GatheredSetWriteLease[count];
        var completions = new ValueTask<bool>[count];

        for (var control = 0; control < 2; control++)
        {
            RentLeases();
            RegisterResponses(responses, leases, completions, control != 0);
            DrainResponses();
        }

        RentLeases();
        var allocated = AllocationMeasurement.WithoutConcurrentGc(
            () => RegisterResponses(responses, leases, completions, false));
        DrainResponses();
        RentLeases();
        var positiveControl = AllocationMeasurement.WithoutConcurrentGc(
            () => RegisterResponses(responses, leases, completions, true));
        DrainResponses();

        if (allocated != 0 || positiveControl < count * 37L)
        {
            throw new InvalidOperationException(
                $"Response barriers allocated {allocated} bytes (expected 0). " +
                $"Positive control allocated {positiveControl} bytes (expected at least {count * 37L}).");
        }

        void RentLeases()
        {
            for (var index = 0; index < count; index++)
            {
                leases[index] = GatheredSetWriteLease.Rent();
            }
        }

        void DrainResponses()
        {
            for (var index = 0; index < count; index++)
            {
                responses[index].Complete();
                completions[index].AsTask().GetAwaiter().GetResult();
                responses[index].Reset();
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RegisterResponses(BarrierResponse[] responses, GatheredSetWriteLease[] leases,
        ValueTask<bool>[] completions, bool allocateControl)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var index = 0; index < responses.Length; index++)
        {
            completions[index] = leases[index].CompleteResponseAsync(responses[index].Task);

            if (allocateControl)
            {
                GC.KeepAlive(new byte[37]);
            }
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private sealed class BarrierResponse : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _core;

        internal ValueTask<bool> Task => new(this, _core.Version);

        internal void Complete() => _core.SetResult(true);

        internal void Reset() => _core.Reset();

        bool IValueTaskSource<bool>.GetResult(short token) => _core.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }
}

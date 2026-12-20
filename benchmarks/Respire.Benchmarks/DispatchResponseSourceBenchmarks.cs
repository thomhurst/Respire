using BenchmarkDotNet.Attributes;
using Respire.Internal;

namespace Respire.Benchmarks;

/// <summary>
/// Rents, opens, finishes and returns an observed dispatch source per operation, without network
/// noise. Observed routes (facet commands off the native route, cluster, Sentinel, replica routing,
/// retries and hedged reads) pay this cost on every command. Uses only members that also exist on
/// the pinned baseline.
/// </summary>
[MemoryDiagnoser]
public class DispatchResponseSourceBenchmarks
{
    private const int Operations = 16;

    [GlobalSetup]
    public void Setup()
    {
        if (CompletedDispatch() != Operations || CompletedDispatchWithOpenChecks() != Operations)
        {
            throw new InvalidOperationException("Dispatch source validation failed.");
        }
    }

#pragma warning disable RESP009 // Each send returns a completed ValueTask, so Result cannot block.
    // Begin and Finish: a dispatch whose response completes synchronously.
    [Benchmark(OperationsPerInvoke = Operations)]
    public int CompletedDispatch()
    {
        var total = 0;

        for (var i = 0; i < Operations; i++)
        {
            total += DispatchResponseSource<int>.Run(1, static (value, _) => new ValueTask<int>(value)).Result;
        }

        return total;
    }

    // Begin, two IsOpen probes (as a borrowed observation makes) and Finish.
    [Benchmark(OperationsPerInvoke = Operations)]
    public int CompletedDispatchWithOpenChecks()
    {
        var total = 0;

        for (var i = 0; i < Operations; i++)
        {
            total += DispatchResponseSource<int>.Run(1, static (value, observation) =>
                new ValueTask<int>(observation.IsOpen && observation.IsOpen ? value : 0)).Result;
        }

        return total;
    }
#pragma warning restore RESP009
}

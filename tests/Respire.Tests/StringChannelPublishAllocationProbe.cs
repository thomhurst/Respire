using System.Runtime.CompilerServices;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using Respire.Tests.Networking;

namespace Respire.Tests;

// Runs in a child process with tiered compilation off: tier-0 code and tier transitions
// allocate on the measuring thread, which would hide the steady-state result.
internal static class StringChannelPublishAllocationProbe
{
    private const string ProbeRuntime = "RESPIRE_STRING_CHANNEL_PUBLISH_ALLOCATION_PROBE_RUNTIME";
    private const string Channel = "respire:benchmark:pubsub:0123456789abcdef0123456789abcdef";
    private const int Iterations = 100;

    internal static Task RunAsync()
    {
        var start = AsyncFlushSignalTests.CreateProbeStartInfo(Environment.ProcessPath,
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"), typeof(StringChannelPublishAllocationProbe).Assembly.Location);
        start.Environment[ProbeRuntime] = Environment.Version.ToString();
        start.Environment["DOTNET_TieredCompilation"] = "0";
        return AsyncFlushSignalTests.RunProbeAsync(start, TimeSpan.FromSeconds(30));
    }

    internal static int? RunIfRequested()
    {
        var expectedRuntime = Environment.GetEnvironmentVariable(ProbeRuntime);

        if (expectedRuntime is null)
        {
            return null;
        }

        try
        {
            if (expectedRuntime != Environment.Version.ToString())
            {
                throw new InvalidOperationException(
                    $"String channel publish probe expected runtime {expectedRuntime}, got {Environment.Version}.");
            }

            MeasureChannelArguments();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void MeasureChannelArguments()
    {
        var buffer = new WriteBuffer(4096);
        var prefix = new KeyPrefix("events:");

        try
        {
            _ = Measure(buffer, prefix, Path.String);
            _ = Measure(buffer, prefix, Path.Control);
            _ = Measure(buffer, prefix, Path.Channel);

            var allocated = AllocationMeasurement.WithoutConcurrentGc(() => Measure(buffer, prefix, Path.String));
            var control = AllocationMeasurement.WithoutConcurrentGc(() => Measure(buffer, prefix, Path.Control));
            var channel = AllocationMeasurement.WithoutConcurrentGc(() => Measure(buffer, prefix, Path.Channel));
            Console.WriteLine($"String channel argument: {allocated} bytes; RespireChannel conversion: {channel} bytes; positive control: {control} bytes ({Iterations * 2} arguments each).");

            if (allocated != 0 || control < 37L * Iterations * 2)
            {
                throw new InvalidOperationException(
                    $"String channel arguments allocated {allocated} bytes (expected 0). " +
                    $"Positive control allocated {control} bytes (expected at least {37L * Iterations * 2}).");
            }
        }
        finally
        {
            buffer.Release();
        }
    }

    private enum Path
    {
        String,
        Control,
        Channel,
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Measure(WriteBuffer buffer, KeyPrefix prefix, Path path)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < Iterations; i++)
        {
            if (path == Path.Channel)
            {
                // The pre-change path: the implicit string conversion copies the channel bytes.
                Write(buffer, new RespireChannel(Channel).AsValue());
                Write(buffer, new RespireChannel(Channel).Prepend(prefix.Bytes).AsValue());
                continue;
            }

            Write(buffer, RespireClient.ChannelArgument(null, Channel));
            Write(buffer, RespireClient.ChannelArgument(prefix, Channel));

            if (path == Path.Control)
            {
                GC.KeepAlive(new byte[37]);
                GC.KeepAlive(new byte[37]);
            }
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    internal static void Write(WriteBuffer buffer, RespireValue value)
    {
        buffer.Reset();
        var writer = new RespWriter(buffer);
        value.WriteTo(ref writer);
        writer.Complete();
    }
}

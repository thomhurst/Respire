using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Internal;

namespace Respire.Tests.Networking;

// Runs Lua engine inspection in a fresh child before runner startup. The no-GC region is
// process-wide, so runner and leftover background activity can end it in the test process.
internal static class ScriptingEngineAllocationProbe
{
    private const string ProbeMode = "RESPIRE_SCRIPTING_ENGINE_ALLOCATION_PROBE";
    private const string ProbeRuntime = "RESPIRE_SCRIPTING_ENGINE_ALLOCATION_RUNTIME";
    private const int Iterations = 32;
    private const int ControlBytes = 37;

    private static object? _allocationControl;

    // Modes: "plain" and "header" select the source; "allocating" makes the ordinary path allocate.
    internal static Task RunAsync(string mode)
    {
        var start = AsyncFlushSignalTests.CreateProbeStartInfo(Environment.ProcessPath,
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"), typeof(ScriptingEngineAllocationProbe).Assembly.Location);
        start.Environment[ProbeMode] = mode;
        start.Environment[ProbeRuntime] = Environment.Version.ToString();
        return AsyncFlushSignalTests.RunProbeAsync(start, TimeSpan.FromSeconds(30));
    }

    internal static int? RunIfRequested()
    {
        var mode = Environment.GetEnvironmentVariable(ProbeMode);

        if (mode is null)
        {
            return null;
        }

        try
        {
            if (Environment.GetEnvironmentVariable(ProbeRuntime) != Environment.Version.ToString())
            {
                throw new InvalidOperationException("Scripting engine allocation probe runtime differs from parent.");
            }

            Measure(mode);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    internal static Cmd1 CreateCommand(bool header)
    {
        var source = new byte[1024 * 1024];
        (header ? "#!lua\nreturn 42"u8 : "return 42"u8).CopyTo(source);
        return new Cmd1(Verbs.Eval, source);
    }

    private static void Measure(string mode)
    {
        var allocating = mode == "allocating";
        var command = CreateCommand(mode == "header");

        if (ScriptingEngineInfo.ExpectedEngine(in command, "EVAL") != "lua")
        {
            throw new InvalidOperationException("Large Lua source must resolve to the lua engine.");
        }

        MeasureEngineInspection(command, allocating);
        MeasureEngineInspection(command, true);
        var (normal, control) = AllocationMeasurement.WithoutConcurrentGc(() =>
            (MeasureEngineInspection(command, allocating), MeasureEngineInspection(command, true)));

        if (control < Iterations * ControlBytes)
        {
            throw new InvalidOperationException($"Allocation control observed only {control} bytes.");
        }

        if (normal != 0)
        {
            throw new InvalidOperationException($"Expected zero engine inspection allocations, got {normal} bytes.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureEngineInspection(Cmd1 command, bool allocate)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < Iterations; i++)
        {
            GC.KeepAlive(ScriptingEngineInfo.ExpectedEngine(in command, "EVAL"));

            if (allocate)
            {
                _allocationControl = new byte[ControlBytes];
            }
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}

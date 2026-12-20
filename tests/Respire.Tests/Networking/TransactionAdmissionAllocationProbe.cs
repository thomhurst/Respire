using System.Runtime.CompilerServices;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Tests.Networking;

// Measures MULTI/SET/EXEC admission with and without a command timeout in a fresh child,
// before runner startup. In the runner process admission ran tier-0 code (240 bytes per
// commit) that a tier-1 recompile could replace mid-series, so the child disables tiering.
internal static class TransactionAdmissionAllocationProbe
{
    private const string ProbeMode = "RESPIRE_TRANSACTION_ADMISSION_ALLOCATION_PROBE";
    private const int Commits = 32;
    private const int ControlBytes = 37;

    // A completed caller can rent its next response source before the receive loop drops
    // its reference to the previous one. With a single pooled source that rent misses and
    // allocates a new 312-byte source, so the warmup leaves this many sources in the pool.
    private const int PooledSources = 8;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);
    private static readonly byte[] Queued = "+QUEUED\r\n"u8.ToArray();
    private static readonly byte[] Committed = "*1\r\n+OK\r\n"u8.ToArray();

    internal static Task RunAsync()
    {
        var start = AsyncFlushSignalTests.CreateProbeStartInfo(Environment.ProcessPath,
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"), typeof(TransactionAdmissionAllocationProbe).Assembly.Location);
        start.Environment[ProbeMode] = Environment.Version.ToString();
        start.Environment["DOTNET_TieredCompilation"] = "0";
        return AsyncFlushSignalTests.RunProbeAsync(start, TimeSpan.FromSeconds(30));
    }

    internal static int? RunIfRequested()
    {
        var runtime = Environment.GetEnvironmentVariable(ProbeMode);

        if (runtime is null)
        {
            return null;
        }

        try
        {
            if (runtime != Environment.Version.ToString())
            {
                throw new InvalidOperationException("Transaction admission probe runtime differs from parent.");
            }

            StartFixedTwoWorkerPool();
            Measure();
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    // The measuring thread queues the flush wake, and a growing pool can start a worker on the
    // queuing thread. Start both workers of a fixed pool first.
    private static void StartFixedTwoWorkerPool()
    {
        ThreadPool.GetMinThreads(out _, out var minIo);
        ThreadPool.GetMaxThreads(out _, out var maxIo);

        if (!ThreadPool.SetMinThreads(2, minIo) || !ThreadPool.SetMaxThreads(2, maxIo))
        {
            throw new InvalidOperationException("Could not configure the isolated two-worker pool.");
        }

        using var entered = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        using var finished = new CountdownEvent(2);

        for (var i = 0; i < 2; i++)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                entered.Signal();
                release.Wait(Limit);
                finished.Signal();
            }, 0, preferLocal: false);
        }

        try
        {
            if (!entered.Wait(Limit))
            {
                throw new TimeoutException("Workers did not start.");
            }
        }
        finally
        {
            release.Set();

            if (!finished.Wait(Limit))
            {
                throw new TimeoutException("Workers did not finish warming.");
            }
        }
    }

    // Measure admission only, excluding transaction construction and reply waits; the wire
    // result is checked for every commit. The child entry thread is not a pool thread, so the
    // first command queues the flush wake instead of running the flush loop and its socket
    // send inline, and both pool workers stay free for network work. Deadlines are stamped
    // during admission, so a per-commit timeout cost still lands on this thread.
#pragma warning disable RESP009 // Only the child entry thread blocks; both warmed pool workers remain available for network work.
    private static void Measure()
    {
        var timedServer = CreateCommitServer();
        var untimedServer = CreateCommitServer();
        RespireConnection? timed = null;
        RespireConnection? untimed = null;

        try
        {
            timed = RespireConnection.ConnectAsync("127.0.0.1", timedServer.Port,
                new RespireConnectionOptions { Protocol = RespireProtocol.Resp2, CommandTimeout = Timeout }).GetAwaiter().GetResult();
            untimed = RespireConnection.ConnectAsync("127.0.0.1", untimedServer.Port,
                new RespireConnectionOptions { Protocol = RespireProtocol.Resp2, CommandTimeout = null }).GetAwaiter().GetResult();
            var body = "*3\r\n$3\r\nSET\r\n$1\r\nk\r\n$1\r\nv\r\n"u8.ToArray();
            FillSourcePool(timed, body);
            using var completed = new ManualResetEventSlim();
            Action signal = completed.Set;
            MeasureStarts(timed, body, completed, signal, false);
            MeasureStarts(untimed, body, completed, signal, false);
            MeasureStarts(timed, body, completed, signal, true);
            var measured = AllocationMeasurement.WithoutConcurrentGc(() => (
                Timed: MeasureStarts(timed, body, completed, signal, false),
                Untimed: MeasureStarts(untimed, body, completed, signal, false),
                Control: MeasureStarts(timed, body, completed, signal, true)));
            Console.WriteLine($"Transaction admission allocations ({Commits} commits): timed={measured.Timed}, untimed={measured.Untimed}, control={measured.Control}.");

            // A timeout must add nothing to admission.
            if (measured.Timed > measured.Untimed)
            {
                throw new InvalidOperationException(
                    $"A command timeout added {measured.Timed - measured.Untimed} bytes to {Commits} transaction admissions.");
            }

            if (measured.Control < measured.Timed + Commits * ControlBytes)
            {
                throw new InvalidOperationException(
                    $"Expected the control to add at least {Commits * ControlBytes} bytes; observed {measured.Timed} and {measured.Control} bytes.");
            }
        }
        finally
        {
            untimed?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            timed?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            untimedServer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            timedServer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    // Overlapping commits hold one response source each, so all of them return to the pool.
    private static void FillSourcePool(RespireConnection connection, byte[] body)
    {
        var commits = new Task<RespValue>[PooledSources];

        for (var i = 0; i < commits.Length; i++)
        {
            commits[i] = connection.SendTransactionAsync(body, commandCount: 1).AsTask();
        }

        foreach (var commit in commits)
        {
            using var reply = commit.WaitAsync(Limit).GetAwaiter().GetResult();
            RequireCommitted(reply);
        }
    }
#pragma warning restore RESP009

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureStarts(RespireConnection connection, byte[] body,
        ManualResetEventSlim completed, Action signal, bool control)
    {
        long allocated = 0;

        for (var i = 0; i < Commits; i++)
        {
            completed.Reset();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var commit = connection.SendTransactionAsync(body, commandCount: 1);

            if (control)
            {
                GC.KeepAlive(new byte[ControlBytes]);
            }

            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            var awaiter = commit.GetAwaiter();

            if (!awaiter.IsCompleted)
            {
                awaiter.UnsafeOnCompleted(signal);

                if (!completed.Wait(Limit))
                {
                    throw new TimeoutException("Commit allocation fixture did not reply.");
                }
            }

            using var reply = awaiter.GetResult();
            RequireCommitted(reply);
        }

        return allocated;
    }

    private static void RequireCommitted(RespValue reply)
    {
        var results = reply.AsArray();

        if (results.Length != 1 || results[0].AsString() != "OK")
        {
            throw new InvalidOperationException("The measured transaction did not commit SET.");
        }
    }

    private static FakeRespServer CreateCommitServer() => new()
    {
        ReplyOverride = (_, command) => command switch
        {
            "SET k v" => Queued,
            "EXEC" => Committed,
            _ => FakeRespServer.OkReply,
        },
    };
}

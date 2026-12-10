namespace Respire.Analyzers.Tests;

/// <summary>
/// A stand-in for the public Respire surface the rules key off. Compiling against a stub rather
/// than the real assembly keeps the harness on one reference-assembly set and makes each test's
/// inputs obvious; the rules match types by fully qualified name, so the stub is indistinguishable.
/// </summary>
internal static class RespireApiStub
{
    public const string Source = """
        #nullable enable annotations
        using System;
        using System.Runtime.CompilerServices;
        using System.Threading.Tasks;

        namespace Respire
        {
            public readonly struct RespireResult : IDisposable
            {
                public int Count => 0;
                public RespireResult this[int index] => default;
                public string AsString() => string.Empty;
                public long AsInteger() => 0;
                public System.Collections.Generic.IEnumerator<RespireResult> GetEnumerator() => throw new NotSupportedException();
                public void Dispose() { }
            }

            public readonly struct RespireLease : IDisposable
            {
                public bool IsNull => false;
                public int Length => 0;
                public void Dispose() { }
            }

            public sealed class RespirePending<T>
            {
                public bool IsCompleted => true;
                public bool HasResult => true;
                public T Result => default(T);
            }

            public readonly struct RespireBatchResult { }
            public readonly struct RespireAofAcknowledgementResult { }

            public sealed class RespireBatch : IAsyncDisposable
            {
                public BatchHashCommands Hashes => new BatchHashCommands();
                public RespirePending<string> GetStringAsync(string key) => new RespirePending<string>();
                public RespirePending<long> IncrementAsync(string key) => new RespirePending<long>();
                public ValueTask DisposeAsync() => default;
                public ValueTask SendAsync() => default;
                public ValueTask<RespireBatchResult> ExecuteAsync(System.Threading.CancellationToken cancellationToken = default) => default;
                public ValueTask<RespireBatchResult> TryExecuteAsync() => default;
                public ValueTask<long> ExecuteAndWaitForReplicationAsync(int replicas, TimeSpan timeout, System.Threading.CancellationToken cancellationToken = default) => default;
                public ValueTask<RespireAofAcknowledgementResult> ExecuteAndWaitForAofAsync(bool requireLocal, int replicas, TimeSpan timeout, System.Threading.CancellationToken cancellationToken = default) => default;
            }

            public abstract class RespireTransactionBase : IAsyncDisposable
            {
                public BatchHashCommands Hashes => new BatchHashCommands();
                public RespirePending<string> GetStringAsync(string key) => new RespirePending<string>();
                public ValueTask DisposeAsync() => default;
            }

            public sealed class RespireTransaction : RespireTransactionBase
            {
                public ValueTask CommitAsync() => default;
            }

            public sealed class RespireWatchedTransaction : RespireTransactionBase
            {
                public ValueTask<bool> CommitAsync() => default;
            }

            public sealed class BatchHashCommands
            {
                public RespirePending<string> GetStringAsync(string key, string field) => new RespirePending<string>();
            }

            public readonly struct RespireLexBound
            {
                public static RespireLexBound Min => default;
                public static RespireLexBound Max => default;
                public static RespireLexBound Inclusive(string value) => default;
                public static RespireLexBound Exclusive(string value) => default;
                public static implicit operator RespireLexBound(string value) => default;
            }

            public readonly struct RespireLexRange
            {
                public RespireLexRange(RespireLexBound Minimum, RespireLexBound Maximum) { }
                public RespireLexRange(string minimum, string maximum) { }
            }

            public sealed class RespireClient
            {
                public ValueTask<RespireResult> ExecuteAsync(string command, params string[] args) => default;
                public ValueTask<RespireResult> ExecuteLeaseAsync(string command, params string[] args) => default;
                public ValueTask<RespireLease> GetLeaseAsync(string key) => default;
                public RespireBatch CreateBatch() => new RespireBatch();
                public RespireTransaction CreateTransaction() => new RespireTransaction();
                public ValueTask<RespireWatchedTransaction> CreateTransactionAsync(params string[] keys) => default;
            }
        }
        """;
}

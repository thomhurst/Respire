using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using Reservoir;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire;

public sealed partial class RespireClient
{
    private bool TryGetDirectReplyCluster<TCommand>(in TCommand command,
        [NotNullWhen(true)] out ClusterRouter? cluster) where TCommand : struct, IRespCommand
    {
        cluster = _core.Cluster;
        // Cache fences and server-local cursors keep the normal route. StringOrNullAsync
        // lacks an outer streaming exclusion, so this shared cluster guard must retain it.
        // Opt-in circuits use the response path: endpoint health completes before caller
        // conversion, and every redirect or retired generation reacquires admission.
        return cluster is not null && _core.Circuits is null && _core.ClientCache is null
            && command.ReadKind != ReadCommandKind.CursorRead && command is not IStreamingRespCommand;
    }

    private ValueTask<TResult> SendOnReadyClusterAsync<TCommand, TResult, TSend>(
        string operation, ClusterRouter cluster, in TCommand command, CancellationToken cancellationToken, TSend sender,
        RespireTelemetry.ErrorObservation observation)
        where TCommand : struct, IRespCommand
        where TSend : struct, IClusterReadySend<TResult>
    {
        var slot = command.TryGetClusterSlot(out var commandSlot) ? commandSlot : (int?)null;

        if (cluster.IsBacklogDraining(slot))
        {
            return SendOnReadyClusterSlowAsync<TCommand, TResult, TSend>(operation, cluster, command, cancellationToken, sender, observation);
        }

        RespireConnection? connection;
        // Acquisition throws only for cancellation or disposal, and both persist. The async
        // path acquires again, then observes and publishes that failure exactly as before.
        // Both checks run before TryGetReadyConnection, so a throwing call selected no
        // connection and advanced no round-robin; repeating it has no side effects.
        try
        {
            connection = cluster.TryAcquireReadyConnection(slot, cancellationToken);
        }
        catch (Exception) { connection = null; }

        if (connection is null || cluster.IsBacklogDraining(slot))
        {
            return SendOnReadyClusterSlowAsync<TCommand, TResult, TSend>(operation, cluster, command, cancellationToken, sender, observation);
        }

        ValueTask<TResult> response;

        try
        {
            response = sender.Send(connection, operation, in command, cancellationToken, observation,
                RespireTelemetry.CaptureOperationStart(operation));
        }
        catch (Exception error)
        {
            // Synchronous enqueue failures take the same recovery checks as reply failures.
            response = ValueTask.FromException<TResult>(error);
        }
        // MOVED, ASK, READONLY and retirement arrive with the reply, so this method cannot hand the
        // sender's ValueTask straight back. A pooled source observes it without an async state machine box.
        return ClusterReadyResponse<TCommand, TResult, TSend>.Create(
            this, operation, cluster, in command, cancellationToken, sender, observation, slot, connection, response);
    }

    /// <summary>How a ready cluster send handles a failed reply.</summary>
    internal enum ClusterReplyFailure
    {
        Publish,
        Unwrap,
        ResumeRetired,
        ResumeRejected
    }

    // The async slow path and ClusterReadyResponse share this decision and the resume below, so
    // their filter order cannot drift.
    private static ClusterReplyFailure ClassifyReadyClusterFailure(ClusterRouter cluster, Exception error, int? slot,
        CancellationToken cancellationToken) => error switch
        {
            // A caller converter can throw a Redis-shaped exception after success.
            // It must never be mistaken for a rejected command and replayed.
            ClusterConverterException => ClusterReplyFailure.Unwrap,
            RespireConnectionRetiredException when cluster.CanRetryRetirement(0, cancellationToken) => ClusterReplyFailure.ResumeRetired,
            RespireServerException rejection when ClusterRouter.CanRecover(rejection, slot) => ClusterReplyFailure.ResumeRejected,
            _ => ClusterReplyFailure.Publish,
        };

    private ValueTask<RespValue> ResumeReadyClusterSendAsync<TCommand>(ClusterReplyFailure failure, Exception error,
        string operation, TCommand command, RespireConnection connection, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation)
        where TCommand : struct, IRespCommand
        => failure == ClusterReplyFailure.ResumeRetired
            ? ResumeRetiredClusterSendAsync(operation, command, connection, (RespireConnectionRetiredException)error,
                RespireReadFrom.Primary, cancellationToken, observation: observation)
            : ResumeRejectedClusterSendAsync(operation, command, connection, (RespireServerException)error,
                RespireReadFrom.Primary, cancellationToken, observation: observation);

    // Cold routing and acquisition failures. Ready sends use ClusterReadyResponse; both share
    // ClassifyReadyClusterFailure and ResumeReadyClusterSendAsync.
#if NET
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
#endif
    private async ValueTask<TResult> SendOnReadyClusterSlowAsync<TCommand, TResult, TSend>(
        string operation, ClusterRouter cluster, TCommand command, CancellationToken cancellationToken, TSend sender,
        RespireTelemetry.ErrorObservation observation)
        where TCommand : struct, IRespCommand
        where TSend : struct, IClusterReadySend<TResult>
    {
        try
        {
            var slot = command.TryGetClusterSlot(out var commandSlot) ? commandSlot : (int?)null;
            var connection = cluster.ShouldBacklog(_backlogPolicy, slot) ? null : cluster.TryAcquireReadyConnection(slot, cancellationToken);
            RespValue response;

            if (connection is null)
            {
                // Discovery and connection initialization borrow the same conversion owner.
                response = await SendCoreAsync(operation, command, cancellationToken, RespireCommandFlags.None,
                    allowReadFrom: true, cursorAffinity: null, observation: observation, observeErrors: false).ConfigureAwait(false);
            }
            else
            {
                var failure = ClusterReplyFailure.Publish;

                try
                {
                    return await sender.Send(connection, operation, in command, cancellationToken, observation,
                        RespireTelemetry.CaptureCommandDurationStart(operation)).ConfigureAwait(false);
                }
                catch (Exception error) when ((failure = ClassifyReadyClusterFailure(cluster, error, slot, cancellationToken))
                    != ClusterReplyFailure.Publish)
                {
                    if (failure == ClusterReplyFailure.Unwrap)
                    {
                        ExceptionDispatchInfo.Capture(error.InnerException!).Throw();
                        throw;
                    }

                    response = await ResumeReadyClusterSendAsync(failure, error, operation, command, connection,
                        cancellationToken, observation).ConfigureAwait(false);
                }
            }

            var transferred = false;

            try
            {
                var result = sender.Convert(in response);
                transferred = sender.TransferOwnership;
                return result;
            }
            finally
            {
                if (!transferred)
                {
                    response.Dispose();
                }
            }
        }
        catch (Exception error)
        {
            observation.Final(error);
            throw;
        }
    }

    /// <summary>
    /// Observes one ready cluster reply and replays it after a redirect or retirement, as the
    /// async slow path does. Pooled per command/result/sender triple; recycled after GetResult.
    /// </summary>
    internal sealed class ClusterReadyResponse<TCommand, TResult, TSend> : IValueTaskSource<TResult>
        where TCommand : struct, IRespCommand
        where TSend : struct, IClusterReadySend<TResult>
    {
        private static readonly ObjectPool<ClusterReadyResponse<TCommand, TResult, TSend>, PoolPolicy> Pool = new(4096);

        private ManualResetValueTaskSourceCore<TResult> _core = new() { RunContinuationsAsynchronously = false };
        private readonly Action _complete;
        private RespireClient? _client;
        private string? _operation;
        private ClusterRouter? _cluster;
        private TCommand _command;
        private TSend _sender;
        private CancellationToken _cancellationToken;
        private RespireTelemetry.ErrorObservation _observation;
        private int? _slot;
        private RespireConnection? _connection;
        private ExecutionContext? _context;
        private ValueTask<TResult> _response;
        private Exception? _replyFailure;
        private ValueTask<RespValue> _recovery;
        private bool _recovering;

        private ClusterReadyResponse() => _complete = Complete;

        internal static ValueTask<TResult> Create(RespireClient client, string operation, ClusterRouter cluster,
            in TCommand command, CancellationToken cancellationToken, TSend sender,
            RespireTelemetry.ErrorObservation observation, int? slot, RespireConnection connection, ValueTask<TResult> response)
        {
            var source = Pool.Rent();
            source._client = client;
            source._operation = operation;
            source._cluster = cluster;
            source._command = command;
            source._sender = sender;
            source._cancellationToken = cancellationToken;
            source._observation = observation;
            source._slot = slot;
            source._connection = connection;
            // Recovery starts from a reply continuation. Run it in the caller's flow, as an awaiting
            // async method would. Capture returns the current context without allocating.
            source._context = ExecutionContext.Capture();
            // Take the token first: an inline completion can publish before Create returns.
            var pending = new ValueTask<TResult>(source, source._core.Version);
            source.Observe(response);
            return pending;
        }

        private void Observe(ValueTask<TResult> response)
        {
            _response = response;

            if (response.IsCompleted)
            {
                Consume();
            }
            else
            {
                response.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_complete);
            }
        }

        private void Recover(ValueTask<RespValue> recovery)
        {
            _recovery = recovery;
            _recovering = true;

            if (recovery.IsCompleted)
            {
                Consume();
            }
            else
            {
                recovery.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_complete);
            }
        }

        private void Complete()
        {
            // A sender that converted on the connection runs no caller code when its reply is read, and
            // awaiters restore their own context, so a successful reply publishes from here. Built-in
            // sources also report a RESP error such as MOVED as a successful status and throw only when
            // read; that failure, which can replay the command, is handled in the caller's flow. So are
            // a recovery reply and a reply whose GetResult runs the caller's converter.
            if (!_recovering && !_sender.ConvertsOnResult && _response.IsCompletedSuccessfully)
            {
                var response = _response;
                _response = default;
                TResult result;

                try
                {
                    result = response.GetAwaiter().GetResult();
                }
                catch (Exception error)
                {
                    _replyFailure = error;
                    ConsumeInCallerFlow();
                    return;
                }

                Publish(result, null);
            }
            else
            {
                ConsumeInCallerFlow();
            }
        }

        private void ConsumeInCallerFlow()
        {
            if (_context is { } context)
            {
                ExecutionContext.Run(context, static state => ((ClusterReadyResponse<TCommand, TResult, TSend>)state!).Consume(), this);
            }
            else
            {
                Consume();
            }
        }

        private void Consume()
        {
            TResult result = default!;
            Exception? failure = null;
            ValueTask<RespValue> recovery = default;
            var recover = false;

            try
            {
                if (_recovering)
                {
                    result = ConvertRecovery();
                }
                else
                {
                    // Complete() may already have read a failed reply outside the caller's flow.
                    var error = _replyFailure;
                    _replyFailure = null;

                    if (error is null)
                    {
                        var response = _response;
                        _response = default;

                        try
                        {
                            result = response.GetAwaiter().GetResult();
                        }
                        catch (Exception readError)
                        {
                            error = readError;
                        }
                    }

                    if (error is not null)
                    {
                        switch (ClassifyReadyClusterFailure(_cluster!, error, _slot, _cancellationToken))
                        {
                            case ClusterReplyFailure.Publish:
                                failure = error;
                                break;
                            case ClusterReplyFailure.Unwrap:
                                failure = error.InnerException!;
                                break;
                            case var resume:
                                recovery = _client!.ResumeReadyClusterSendAsync(resume, error, _operation!, _command,
                                    _connection!, _cancellationToken, _observation);
                                recover = true;
                                break;
                        }
                    }
                }
            }
            catch (Exception error) { failure = error; }

            if (recover)
            {
                Recover(recovery);
            }
            else
            {
                Publish(result, failure);
            }
        }

        private TResult ConvertRecovery()
        {
            var recovery = _recovery;
            _recovery = default;
            _recovering = false;
            var response = recovery.GetAwaiter().GetResult();
            var transferred = false;

            try
            {
                var result = _sender.Convert(in response);
                transferred = _sender.TransferOwnership;
                return result;
            }
            finally
            {
                if (!transferred)
                {
                    response.Dispose();
                }
            }
        }

        private void Publish(TResult result, Exception? failure)
        {
            if (failure is not null)
            {
                _observation.Final(failure);
            }
            // Publishing can run the caller inline, which can recycle and re-rent this instance.
            // Release every reference first, and never catch a caller's exception here.
            _client = null;
            _operation = null;
            _cluster = null;
            _command = default;
            _sender = default;
            _cancellationToken = default;
            _observation = default;
            _slot = null;
            _connection = null;
            _context = null;
            // Failures can originate in a caller's cancellation callback, so dispatch them as
            // PooledResponseSource does. Reset preserves this property across pooled reuse.
            _core.RunContinuationsAsynchronously = failure is not null;

            if (failure is null)
            {
                _core.SetResult(result);
            }
            else
            {
                _core.SetException(failure);
            }
        }

        TResult IValueTaskSource<TResult>.GetResult(short token)
        {
            // GetStatus validates the token first, so a stale token throws before the try and can
            // never return this source to the pool twice. A matched token's stored failure still recycles it.
            if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending)
            {
                throw new InvalidOperationException("The cluster response has not completed.");
            }

            try
            {
                return _core.GetResult(token);
            }
            finally { Pool.Return(this); }
        }

        ValueTaskSourceStatus IValueTaskSource<TResult>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<TResult>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);

        private readonly struct PoolPolicy : IPooledObjectPolicy<ClusterReadyResponse<TCommand, TResult, TSend>>
        {
            public ClusterReadyResponse<TCommand, TResult, TSend> Create() => new();

            public bool TryReset(ClusterReadyResponse<TCommand, TResult, TSend> source)
            {
                source._core.Reset();
                return true;
            }
        }
    }

    internal interface IClusterReadySend<TResult>
    {
        ValueTask<TResult> Send<TCommand>(RespireConnection connection, string operation,
            in TCommand command, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation,
            RespireTelemetry.OperationStart durationStarted)
            where TCommand : struct, IRespCommand;

        TResult Convert(in RespValue response);

        bool TransferOwnership
        {
            get;
        }

        /// <summary>
        /// True when reading the sent reply's result runs caller code, so a completed reply must
        /// still be consumed in the caller's flow.
        /// </summary>
        bool ConvertsOnResult
        {
            get;
        }
    }

    // Only this variant invokes caller code; built-in string/bytes senders need no converter exception wrapper.
    private readonly struct ClusterConvertedReadySend<TState, TResult>(
        TState state, ResponseConverter<TState, TResult> converter, bool transferOwnership) : IClusterReadySend<TResult>
    {
        public bool TransferOwnership => transferOwnership;

        // The converted pending source runs the converter when its result is read.
        public bool ConvertsOnResult => true;

        public TResult Convert(in RespValue response) => converter(state, in response);

        public ValueTask<TResult> Send<TCommand>(RespireConnection connection, string operation,
            in TCommand command, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation,
            RespireTelemetry.OperationStart durationStarted)
            where TCommand : struct, IRespCommand
            => connection.SendConvertedAsync(in command, this,
                static (ClusterConvertedReadySend<TState, TResult> sender, in RespValue response) =>
                {
                    try
                    {
                        return sender.Convert(in response);
                    }
                    catch (Exception error) { throw new ClusterConverterException(error); }
                }, transferOwnership, cancellationToken, operation, observation: observation, durationStarted: durationStarted);
    }

    internal sealed class ClusterConverterException(Exception error)
        : Exception("The command succeeded, but its result converter failed.", error);
}

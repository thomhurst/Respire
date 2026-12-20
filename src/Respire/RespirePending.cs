using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Respire.Internal;

namespace Respire;

/// <summary>The lifecycle state of a deferred batch or transaction result.</summary>
public enum RespirePendingStatus
{
    /// <summary>The containing batch or transaction has not completed.</summary>
    Pending,
    /// <summary>The command produced a result.</summary>
    Succeeded,
    /// <summary>The command or connection failed.</summary>
    Faulted,
    /// <summary>A watched transaction was aborted before commands ran.</summary>
    Aborted,
}

/// <summary>
/// The future result of a command queued on a <see cref="RespireBatch"/> or
/// <see cref="RespireTransaction"/>. It does not run anything itself: await the batch's
/// execution or the transaction's commit, then read <see cref="Result"/>. Reading it earlier
/// throws <see cref="RespirePendingNotReadyException"/>.
/// </summary>
public sealed class RespirePending<T> : IDispatchObservation
{
    private const int StatusMask = 3;
    private const int ErrorRecorded = 4;
    private const int NotReadyRecorded = 8;
    private const int AbortRecorded = 16;
    private const int ErrorInspectionAllowed = 32;
    private const int ObservationClosed = 64;
    private const int ObservationGate = 128;
    private int _state;
    private T? _value;
    // A retry uses failure-only state; terminal publication restores the original exception.
    private object? _failure;
    private int _errorAttempts;
    // The failure endpoint as its parts: a nullable RespireEndpoint would add a flag and padding
    // to every pending. A null host means no endpoint.
    private string? _errorHost;
    private int _errorPort;

    internal static Action<object>? ObservationGateObserverForTests;

    internal RespireTelemetry.ErrorObservation Observation => new(this, 0);

    // Read only while holding this pending's gate. Copies passed to transport retain this
    // single-shot owner; exporters run after releasing the gate.
    private int ErrorAttempts => _failure is RetryObservation retry ? retry.Owner.RetryAttempts : _errorAttempts;

    private Exception? Failure => _failure is RetryObservation retry ? retry.Error : (Exception?)_failure;

    private RespireEndpoint? ErrorEndpoint
    {
        get => _errorHost is null ? (RespireEndpoint?)null : new RespireEndpoint(_errorHost, _errorPort);
        set
        {
            _errorHost = value?.Host;
            _errorPort = value?.Port ?? 0;
        }
    }

    private sealed class RetryObservation(ErrorObservation.FinalOwner owner, Exception? error)
    {
        internal readonly ErrorObservation.FinalOwner Owner = owner;
        internal Exception? Error = error;
    }

    int IDispatchObservation.Attempts(long generation)
    {
        EnterObservationGate();

        try
        {
            return ErrorAttempts;
        }
        finally { ExitObservationGate(); }
    }

    bool IDispatchObservation.IsOpen(long generation)
        => (Volatile.Read(ref _state) & ObservationClosed) == 0;

    RespireEndpoint? IDispatchObservation.Endpoint(long generation)
    {
        EnterObservationGate();

        try
        {
            return ErrorEndpoint;
        }
        finally { ExitObservationGate(); }
    }

    void IDispatchObservation.UseEndpoint(long generation, RespireEndpoint? endpoint)
    {
        EnterObservationGate();

        try
        {
            if ((Volatile.Read(ref _state) & ObservationClosed) == 0)
            {
                ErrorEndpoint = endpoint;
            }
        }
        finally { ExitObservationGate(); }
    }

    void IDispatchObservation.SetAttempts(long generation, int attempts)
    {
        EnterObservationGate();

        try
        {
            if ((Volatile.Read(ref _state) & ObservationClosed) != 0)
            {
                return;
            }

            ErrorPublication.SetAttempts(ref _errorAttempts, finalPublished: false, attempts);

            if (_failure is RetryObservation retry)
            {
                retry.Owner.SetRetryAttempts(_errorAttempts);
            }
        }
        finally { ExitObservationGate(); }
    }

    void IDispatchObservation.Retry(long generation)
    {
        EnterObservationGate();

        try
        {
            if ((Volatile.Read(ref _state) & ObservationClosed) != 0)
            {
                return;
            }

            if (_failure is RetryObservation retry)
            {
                retry.Owner.RecordRetry();
            }
            else
            {
                ErrorPublication.TryRecordRetry(ref _errorAttempts, finalPublished: false);
            }
        }
        finally { ExitObservationGate(); }
    }

    bool IDispatchObservation.Handled(long generation, Exception error, RespireEndpoint? endpoint, bool overrideEndpoint)
    {
        ErrorObservation.Borrower borrower;
        EnterObservationGate();

        try
        {
            if ((Volatile.Read(ref _state) & ObservationClosed) != 0)
            {
                return false;
            }

            if (_failure is not RetryObservation)
            {
                _failure = new RetryObservation(ErrorObservation.StartFailure(_errorAttempts), (Exception?)_failure);
            }

            borrower = ((RetryObservation)_failure).Owner.Borrow();

            if (!overrideEndpoint)
            {
                endpoint = ErrorEndpoint;
            }
        }
        finally { ExitObservationGate(); }

        try
        {
            return borrower.RecordHandled(error, endpoint);
        }
        finally { borrower.Complete(); }
    }

    internal RespirePending()
    {
    }

    /// <summary>The pending result's current lifecycle state.</summary>
    public RespirePendingStatus Status => (RespirePendingStatus)(Volatile.Read(ref _state) & StatusMask);

    /// <summary>Whether the command has reached a terminal state.</summary>
    public bool IsCompleted => Status != RespirePendingStatus.Pending;

    /// <summary>Whether the command completed successfully and its result is available.</summary>
    public bool HasResult => Status == RespirePendingStatus.Succeeded;

    /// <summary>The command failure when <see cref="Status"/> is <see cref="RespirePendingStatus.Faulted"/>.</summary>
    public Exception? Error => Status == RespirePendingStatus.Faulted ? Failure : null;

    /// <summary>Gets a successful result without throwing; returns false for every other state.</summary>
    public bool TryGetResult([MaybeNullWhen(false)] out T value)
    {
        if (Status == RespirePendingStatus.Succeeded)
        {
            value = _value!;
            return true;
        }

        value = default!;
        return false;
    }

    /// <summary>
    /// The command's result. Throws <see cref="RespirePendingNotReadyException"/> if execution has
    /// not started, or <see cref="RespireTransactionAbortedException"/> if a watched key changed.
    /// </summary>
    public T Result
    {
        get
        {
            switch (Status)
            {
                case RespirePendingStatus.Succeeded:
                    return _value!;
                case RespirePendingStatus.Faulted:
                    if ((Volatile.Read(ref _state) & ErrorInspectionAllowed) != 0)
                    {
                        ReportError();
                    }
                    ExceptionDispatchInfo.Capture(Failure!).Throw();
                    return default!;
                case RespirePendingStatus.Aborted:
                    throw ObserveInspection(new RespireTransactionAbortedException(), AbortRecorded);
                default:
                    throw ObserveInspection(new RespirePendingNotReadyException(), NotReadyRecorded);
            }
        }
    }

    // True while nothing has recorded observation state on this pending: no attempts, no retry or
    // failure, and not closed. Connection acquisition can record attempts through the observation
    // (durable batches, backlog recovery), and the transport must then read them at admission.
    // Only the owning batch calls this, after acquisition returns and before admission.
    internal bool HasNoAdmissionObservationState
        => (Volatile.Read(ref _state) & ObservationClosed) == 0 && _failure is null && _errorAttempts == 0;

    // Standalone batch admission calls this instead of stamping through the observation gate.
    // The batch has not handed this pending to the transport, and only the batch completes it,
    // so no other thread reads or writes its observation state yet.
    internal void RecordAdmissionEndpoint(RespireEndpoint? endpoint)
    {
        Debug.Assert((Volatile.Read(ref _state) & ObservationClosed) == 0,
            "Ungated admission stamping requires an open, unpublished pending.");
        ErrorEndpoint = endpoint;
    }

    internal void Succeed(T value)
    {
        _value = value;
        SetStatus(RespirePendingStatus.Succeeded);
    }

    internal void Fail(Exception error)
    {
        EnterObservationGate();

        try
        {
            RespireException.PopulateEndpoint(error, ErrorEndpoint);

            if (_failure is RetryObservation retry)
            {
                retry.Error = error;
            }
            else
            {
                _failure = error;
            }
        }
        finally { ExitObservationGate(); }
        // Execution owns terminal transitions and calls ReportError only after Fail returns.
        SetStatus(RespirePendingStatus.Faulted);
    }

    // A succeeded pending with no retry owner never reads its endpoint or attempts, so its
    // owner can close it with one CAS instead of the gate. A later Fail stays owner-controlled.
    // Returns false when the gated ReportError path is still required.
    internal bool TryCloseSucceeded()
    {
        var state = Volatile.Read(ref _state);

        // A retry owner still needs its shared attempts and ReportError, so leave it open.
        if ((state & (StatusMask | ObservationGate)) != (int)RespirePendingStatus.Succeeded
            || Volatile.Read(ref _failure) is not null)
        {
            return false;
        }

        if ((state & ObservationClosed) == 0
            && Interlocked.CompareExchange(ref _state, state | ObservationClosed, state) != state)
        {
            return false;
        }

        // A gate holder restores the same state, so recheck after closing. Closed observation
        // rejects new retry state, and ReportError still completes an owner that raced in.
        if (Volatile.Read(ref _failure) is not null)
        {
            return false;
        }

        _errorHost = null;
        return true;
    }

    // The batch/transaction owner reports after its correction and resource cleanup.
    // Reading Result again, or creating its summary, must not repeat this boundary.
    internal bool ReportError()
    {
        if (TryCloseSucceeded())
        {
            return false;
        }

        ErrorObservation.FinalOwner owner;
        int attempts;
        Exception? error;
        RespireEndpoint? endpoint;
        bool faulted;
        EnterObservationGate();

        try
        {
            faulted = Status == RespirePendingStatus.Faulted;
            attempts = _errorAttempts = ErrorAttempts;
            var failure = Failure;
            owner = _failure is RetryObservation retry ? retry.Owner : default;
            _failure = failure;
            endpoint = ErrorEndpoint;
            _errorHost = null;
            Interlocked.Or(ref _state, ObservationClosed);
            error = faulted && (Interlocked.Or(ref _state, ErrorRecorded) & ErrorRecorded) == 0 ? failure : null;
        }
        finally { ExitObservationGate(); }

        ErrorObservation.FinishFinal(owner, error, retryAttempts: attempts, endpoint: endpoint);
        return faulted;
    }

    private TException ObserveInspection<TException>(TException error, int flag) where TException : Exception
    {
        if ((Interlocked.Or(ref _state, flag) & flag) == 0)
        {
            ErrorObservation.FinishFinal(default, error);
        }

        return error;
    }

    internal void AdvanceErrorAttempt() => AddErrorAttempts(1);

    internal void AddErrorAttempts(int attempts)
    {
        EnterObservationGate();

        try
        {
            if ((Volatile.Read(ref _state) & ObservationClosed) != 0)
            {
                return;
            }

            _errorAttempts = ErrorAttempts;
            ErrorPublication.TryAddAttempts(ref _errorAttempts, finalPublished: false, attempts);

            if (_failure is RetryObservation retry)
            {
                retry.Owner.SetRetryAttempts(_errorAttempts);
            }
        }
        finally { ExitObservationGate(); }
    }

    // Serialize only observation state with a bit in existing storage. Public callers can
    // hold the pending's monitor without interfering; no gate field or success allocation
    // is needed. Never run telemetry callbacks while holding this non-reentrant gate.
    private void EnterObservationGate()
    {
        Volatile.Read(ref ObservationGateObserverForTests)?.Invoke(this);
        var spinner = new SpinWait();

        while (true)
        {
            var state = Volatile.Read(ref _state);

            if ((state & ObservationGate) == 0
                && Interlocked.CompareExchange(ref _state, state | ObservationGate, state) == state)
            {
                return;
            }

            spinner.SpinOnce();
        }
    }

    private void ExitObservationGate() => Interlocked.And(ref _state, ~ObservationGate);

    internal void Abort() => SetStatus(RespirePendingStatus.Aborted);

    internal void AllowErrorInspection() => Interlocked.Or(ref _state, ErrorInspectionAllowed);

    // The batch owns terminal transitions. Preserve its reported-error flag if it updates
    // the outcome during cleanup; the flag shares existing status storage instead of adding padding.
    private void SetStatus(RespirePendingStatus status)
    {
        int state;

        do
        {
            state = Volatile.Read(ref _state);
        }
        while (Interlocked.CompareExchange(ref _state, (state & ~StatusMask) | (int)status, state) != state);
    }
}

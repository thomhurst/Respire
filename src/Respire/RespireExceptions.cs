namespace Respire;

/// <summary>Base exception for all Respire failures.</summary>
public class RespireException : Exception
{
    /// <summary>The endpoint associated with this failure, when known.</summary>
    /// <remarks>
    /// Null means no single endpoint is known. An endpoint does not prove that a command was
    /// submitted or executed. General-purpose wrappers do not infer it from their inner exception,
    /// which may describe only one of several failed candidates.
    /// Once populated, the origin is retained. Reusing the same exception instance across
    /// connections preserves the first origin rather than identifying each later failure.
    /// </remarks>
    public RespireEndpoint? Endpoint
    {
        get => Volatile.Read(ref _endpoint)?.Value;
        init => Volatile.Write(ref _endpoint, value is { } endpoint ? new EndpointHolder(endpoint) : null);
    }

    // Publish an immutable reference so readers cannot observe a torn nullable struct.
    private EndpointHolder? _endpoint;

    private sealed class EndpointHolder(RespireEndpoint value)
    {
        internal RespireEndpoint Value
        {
            get;
        } = value;
    }

    // Populate only at a boundary that knows the failed attempt. Never replace an origin
    // with a later retry's selection or a MOVED/ASK destination, and never wrap the error.
    // Connection establishment/abort supplies the physical origin; response sources and
    // deferred conversions use their captured endpoint. Observation completion is the fallback.
    internal static void PopulateEndpoint(Exception error, RespireEndpoint? endpoint)
    {
        if (error is RespireException { HasAmbiguousEndpoint: false } failure && endpoint.HasValue
            && Volatile.Read(ref failure._endpoint) is null)
        {
            Interlocked.CompareExchange(ref failure._endpoint, new EndpointHolder(endpoint.Value), null);
        }
    }

    internal bool IsCommandNotSubmitted
    {
        get; set;
    }

    // Candidate-selection failures have no single origin, even when observation still
    // remembers the last candidate. Keep their individual endpoints on the inner causes.
    internal bool HasAmbiguousEndpoint
    {
        get; init;
    }

    // Only a transparent wrapper opts into classification through its cause.
    // Meaningful wrappers retain their own category and canonical exception type.
    internal virtual Exception? ErrorCause => null;

    // Only explicit definitive-reply wrappers qualify; a transport error with an arbitrary
    // inner server error does not prove that the current command finished.
    internal static RespireServerException? GetDefinitiveServerError(Exception? error) => error switch
    {
        RespireServerException server => server,
        RespireScriptingEngineUnavailableException engine => engine.ServerError,
        _ => null,
    };

    /// <summary>Creates a Respire exception.</summary>
    public RespireException(string message) : base(message)
    {
    }

    /// <summary>Creates a Respire exception with its underlying cause.</summary>
    public RespireException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>The connection failed, was closed by the peer, or was disposed with commands in flight.</summary>
public class RespireConnectionException : RespireException
{
    // Several failed candidates have no single cause; preserve connection meaning.
    internal override Exception? ErrorCause => InnerException is AggregateException { InnerExceptions.Count: not 1 }
        ? null : InnerException;

    /// <summary>Creates a connection exception.</summary>
    public RespireConnectionException(string message) : base(message)
    {
    }

    /// <summary>Creates a connection exception with its underlying cause.</summary>
    public RespireConnectionException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>Credential acquisition, renewal, or authentication failed.</summary>
public sealed class RespireAuthenticationException : RespireConnectionException
{
    internal override Exception? ErrorCause => null;

    /// <summary>Creates a credential acquisition, renewal, or authentication failure.</summary>
    public RespireAuthenticationException(string message) : base(message) { }

    /// <summary>Creates an authentication failure with its underlying cause.</summary>
    public RespireAuthenticationException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>A connection recovery episode exhausted its configured replacement attempts.</summary>
public sealed class RespireReconnectLimitException : RespireConnectionException
{
    internal override Exception? ErrorCause => null;

    /// <summary>Creates a recovery limit exception.</summary>
    public RespireReconnectLimitException(string message) : base(message) { }

    /// <summary>Creates a recovery limit exception with the last connection failure.</summary>
    public RespireReconnectLimitException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>The byte stream violated the RESP protocol; the connection is no longer usable.</summary>
public sealed class RespireProtocolException : RespireException
{
    // The malformed reply started with a TLS record type byte, as a TLS server sends to a plaintext client.
    internal bool IsTlsRecord
    {
        get; init;
    }

    /// <summary>Creates a protocol exception.</summary>
    public RespireProtocolException(string message) : base(message)
    {
    }

    /// <summary>Creates a protocol exception with its underlying cause.</summary>
    public RespireProtocolException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>Respire configuration prevents the requested operation from being used.</summary>
public sealed class RespireConfigurationException : RespireException
{
    /// <summary>Creates a configuration exception.</summary>
    public RespireConfigurationException(string message) : base(message)
    {
    }

    /// <summary>Creates a configuration exception with its underlying cause.</summary>
    public RespireConfigurationException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>A distributed lock could not be acquired because another owner holds it.</summary>
public sealed class RespireLockNotAcquiredException() : RespireException(
    "The distributed lock was not acquired because another owner holds it.");

/// <summary>An unsent batch was disposed, so none of its queued commands ran.</summary>
public sealed class RespireBatchDiscardedException() : RespireException(
    "The batch was disposed before ExecuteAsync; its queued commands were discarded.");

/// <summary>An uncommitted transaction was disposed, so none of its queued commands ran.</summary>
public sealed class RespireTransactionDiscardedException() : RespireException(
    "The transaction was disposed before CommitAsync; its queued commands were discarded.");

/// <summary>A deferred result was read before its batch or transaction executed.</summary>
public sealed class RespirePendingNotReadyException() : RespireException(
    "This result is not available yet: execute the batch (ExecuteAsync) or commit the transaction (CommitAsync) first.");

/// <summary>A watched key changed, so Redis aborted the transaction and no command ran.</summary>
public sealed class RespireTransactionAbortedException() : RespireException(
    "The transaction was aborted — a watched key changed, so no command ran.");

/// <summary>Redis Cluster rejected a watched transaction because its slot owner changed or is migrating.</summary>
/// <remarks>No automatic replay occurs. Start a new watched transaction and re-read its inputs before retrying.
/// This exception is not used for an ambiguous connection failure or an error inside an executed result array.</remarks>
public sealed class RespireTransactionRetryException : RespireException
{
    internal override Exception? ErrorCause => ServerError;

    internal RespireTransactionRetryException(RespireServerException serverError)
        : base("Redis Cluster rejected the watched transaction. Start a new WATCH attempt and re-read all inputs before retrying.", serverError)
    {
        ServerError = serverError;
        Endpoint = serverError.Endpoint;
    }

    /// <summary>The original MOVED, ASK, or READONLY rejection.</summary>
    public RespireServerException ServerError
    {
        get;
    }
}

/// <summary>The server answered a command with a RESP error reply ("-WRONGTYPE ...").</summary>
public sealed class RespireServerException : RespireException
{
    /// <summary>Creates a server exception when the originating command is unknown.</summary>
    public RespireServerException(string message) : this(message, commandName: null)
    {
    }

    /// <summary>Creates a server exception for a named Redis command.</summary>
    public RespireServerException(string message, string? commandName) : base(message)
    {
        Code = ParseCode(message);
        CommandName = commandName;
    }

    /// <summary>
    /// The error's leading code token ("ERR", "WRONGTYPE", "NOSCRIPT", "BUSYGROUP", …), or an
    /// empty string when the reply had no recognizable code.
    /// </summary>
    public string Code
    {
        get;
    }

    /// <summary>The Redis command that produced the error, when known.</summary>
    public string? CommandName
    {
        get;
    }

    // A reply to a redirected command can require correction at a node with no slots.
    internal RespireEndpoint? AskTarget
    {
        get; set;
    }

    /// <summary>Whether retrying may succeed without changing the command.</summary>
    public bool IsTransient => Code is
        RespireErrorCodes.Loading or
        RespireErrorCodes.Busy or
        RespireErrorCodes.ClusterDown or
        RespireErrorCodes.TryAgain or
        RespireErrorCodes.MasterDown;

    /// <summary>
    /// Returns the exception description. When the server rejected a command as unknown, the text adds the
    /// Redis and Valkey releases that introduced it.
    /// </summary>
    /// <remarks>
    /// <see cref="Exception.Message"/> keeps the server's reply unchanged, so error trackers group it as before.
    /// Version details cover Redis and Valkey core commands, not module or other servers' commands.
    /// </remarks>
    public override string ToString()
    {
        var text = base.ToString();

        if (Code != RespireErrorCodes.Err || Internal.CommandIntroductions.Describe(Message) is not { } support)
        {
            return text;
        }

        var details = Environment.NewLine + "Server support: " + support;
        var messageStart = text.IndexOf(Message, StringComparison.Ordinal);
        return messageStart < 0 ? text + details : text.Insert(messageStart + Message.Length, details);
    }

    private static string ParseCode(string message)
    {
        var end = message.IndexOf(' ');
        var token = end < 0 ? message : message[..end];

        foreach (var c in token)
        {
            if (c is not (>= 'A' and <= 'Z') and not (>= '0' and <= '9') and not '_')
            {
                return string.Empty;
            }
        }

        return token;
    }
}

/// <summary>A scripting command failed because its engine is absent from the server's current inventory.</summary>
public sealed class RespireScriptingEngineUnavailableException : RespireException
{
    internal override Exception? ErrorCause => ServerError;

    internal RespireScriptingEngineUnavailableException(string engine, RespireEndpoint endpoint, RespireServerException serverError)
        : base($"Scripting engine '{engine}' is unavailable at {endpoint}. Load the engine on that server before retrying the command.", serverError)
    {
        Engine = engine;
        base.Endpoint = endpoint;
        ServerError = serverError;
    }

    /// <summary>The engine named by the server's command error.</summary>
    public string Engine
    {
        get;
    }

    /// <summary>The endpoint whose connection confirmed the missing engine.</summary>
    public new RespireEndpoint Endpoint => base.Endpoint!.Value;

    /// <summary>The original command error; engine detection does not replay it.</summary>
    public RespireServerException ServerError
    {
        get;
    }
}

/// <summary>Known Redis error reply codes.</summary>
public static class RespireErrorCodes
{
    /// <summary>Generic server error.</summary>
    public const string Err = "ERR";
    /// <summary>Command used against the wrong data type.</summary>
    public const string WrongType = "WRONGTYPE";
    /// <summary>Referenced Lua script is not cached.</summary>
    public const string NoScript = "NOSCRIPT";
    /// <summary>Consumer group already exists.</summary>
    public const string BusyGroup = "BUSYGROUP";
    /// <summary>Authentication is required.</summary>
    public const string NoAuth = "NOAUTH";
    /// <summary>The authenticated user lacks permission.</summary>
    public const string NoPerm = "NOPERM";
    /// <summary>The server is loading data.</summary>
    public const string Loading = "LOADING";
    /// <summary>A script or function is busy.</summary>
    public const string Busy = "BUSY";
    /// <summary>The cluster is unavailable.</summary>
    public const string ClusterDown = "CLUSTERDOWN";
    /// <summary>The cluster asks the client to retry.</summary>
    public const string TryAgain = "TRYAGAIN";
    /// <summary>The master is unavailable.</summary>
    public const string MasterDown = "MASTERDOWN";
    /// <summary>Permanent Redis Cluster slot redirect.</summary>
    public const string Moved = "MOVED";
    /// <summary>Temporary Redis Cluster slot redirect.</summary>
    public const string Ask = "ASK";
    /// <summary>A replica rejected a write.</summary>
    public const string ReadOnly = "READONLY";
    /// <summary>The server rejected a write because of memory policy.</summary>
    public const string Oom = "OOM";
    /// <summary>A transaction was discarded because queueing failed.</summary>
    public const string ExecAbort = "EXECABORT";
    /// <summary>Keys do not hash to one Redis Cluster slot.</summary>
    public const string CrossSlot = "CROSSSLOT";
}

/// <summary>
/// A command exceeded its response or function propagation timeout budget. Commands
/// already enqueued may still execute on the server. Inspect <see cref="Diagnostics"/> for
/// timeouts during connection acquisition or while waiting for queue capacity.
/// </summary>
public sealed class RespireTimeoutException : RespireException
{
    /// <summary>Creates a command timeout exception with an unavailable-connection snapshot.</summary>
    public RespireTimeoutException(string commandName, TimeSpan timeout)
        : this(commandName, timeout, null, RespireTimeoutDiagnostics.Unavailable) { }

    /// <summary>Creates a command timeout exception, preserving an underlying timeout snapshot.</summary>
    public RespireTimeoutException(string commandName, TimeSpan timeout, Exception innerException)
        : this(commandName, timeout, innerException,
            (innerException as RespireTimeoutException)?.Diagnostics ?? RespireTimeoutDiagnostics.Unavailable)
    {
    }

    internal RespireTimeoutException(string commandName, TimeSpan timeout, Exception? innerException,
        RespireTimeoutDiagnostics diagnostics)
        : this(commandName, timeout, innerException, diagnostics, CreateMessage(commandName, timeout, diagnostics)) { }

    // A discovery peer belongs to the inner failure, not to an operation with no selected data connection.
    internal static RespireTimeoutException BeforeConnectionSelection(string commandName, TimeSpan timeout, Exception cause)
        => new(commandName, timeout, cause, RespireTimeoutDiagnostics.Capture(RespireCommandStage.Connecting))
        {
            Endpoint = null,
            HasAmbiguousEndpoint = true,
        };

    private RespireTimeoutException(string commandName, TimeSpan timeout, Exception? innerException,
        RespireTimeoutDiagnostics diagnostics, string message)
        : base(message + " See https://respire.tomlonghurst.dev/docs/guides/timeouts for timeout troubleshooting.", innerException!)
    {
        CommandName = commandName;
        Timeout = timeout;
        Diagnostics = diagnostics;
        Endpoint = diagnostics.Endpoint ?? (innerException as RespireException)?.Endpoint;
    }

    internal static RespireTimeoutException FunctionPropagation(string commandName, TimeSpan timeout, TimeSpan limit, Exception error)
        => new(commandName, timeout, error, RespireTimeoutDiagnostics.Unavailable,
            $"Replica function propagation for {commandName} did not complete within {timeout.TotalMilliseconds:0}ms. " +
            $"Missing-function retries are capped at {limit.TotalSeconds:0.###} seconds, or a shorter RespireOptions.CommandTimeout. " +
            "Disabling or increasing CommandTimeout cannot extend this ceiling. " +
            "Check library replication and replica health.");

    /// <summary>The Redis command whose response or function propagation wait timed out.</summary>
    public string CommandName
    {
        get;
    }

    /// <summary>The response or function propagation timeout budget that elapsed.</summary>
    public TimeSpan Timeout
    {
        get;
    }

    /// <summary>A snapshot captured on the timeout path; unavailable connection fields are null.</summary>
    public RespireTimeoutDiagnostics Diagnostics
    {
        get;
    }

    /// <summary>
    /// Returns the exception description, followed by the counters captured in <see cref="Diagnostics"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="Exception.Message"/> leaves out counters, timings, and the endpoint, so error trackers
    /// can group the same failure. This text keeps them for logs.
    /// </remarks>
    public override string ToString()
    {
        var text = base.ToString();

        if (ReferenceEquals(Diagnostics, RespireTimeoutDiagnostics.Unavailable))
        {
            return text;
        }

        var details = Environment.NewLine + "Timeout diagnostics: " + Diagnostics.Describe();
        var messageStart = text.IndexOf(Message, StringComparison.Ordinal);
        return messageStart < 0 ? text + details : text.Insert(messageStart + Message.Length, details);
    }

    // Keep the message stable for one command, budget, and stage: counters belong in Diagnostics and ToString.
    private static string CreateMessage(string commandName, TimeSpan timeout, RespireTimeoutDiagnostics diagnostics)
        => $"{commandName} timed out after {timeout.TotalMilliseconds:0}ms at stage {diagnostics.Stage}. " +
           (diagnostics.Stage is RespireCommandStage.Connecting or RespireCommandStage.WaitingForCapacity
               ? "The command had not been enqueued on the inspected connection. "
               : "The command may still execute on the server; only the wait was abandoned. ") +
           diagnostics.Hint + " Review RespireOptions.CommandTimeout if the observed latency is expected.";
}

/// <summary>
/// Cancellation observed before a command or exclusive protocol sequence was admitted,
/// including in-flight capacity and credential-renewal waits.
/// It is still an <see cref="OperationCanceledException"/> carrying the caller's token for ordinary
/// callers; lock release uses it as proof that no delete was sent. Every command cancelled in that
/// wait now surfaces this subtype, so code that matches the exact runtime type
/// (<c>GetType() == typeof(OperationCanceledException)</c>) instead of using <c>catch</c> or
/// <c>is</c> sees a different type; the library itself never does.
/// </summary>
internal sealed class RespireCommandNotSubmittedException(OperationCanceledException error)
    : OperationCanceledException(error.Message, error, error.CancellationToken);

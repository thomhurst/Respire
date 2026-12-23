using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>A client row returned by CLIENT LIST.</summary>
public sealed record RespireServerClientInfo(
    long Id,
    string Address,
    string? Name,
    int Database,
    string Flags,
    string Command,
    string? User,
    long AgeSeconds,
    long IdleSeconds,
    IReadOnlyDictionary<string, string> Attributes);

/// <summary>A row returned by SLOWLOG GET.</summary>
public readonly record struct RespireSlowLogEntry(
    long Id,
    DateTimeOffset Timestamp,
    TimeSpan Duration,
    [param: SuppressMessage("Performance", "CA1819:Properties should not return arrays",
        Justification = "Response DTO retains its existing array storage without copying on access.")]
    string[] Command,
    string? ClientAddress,
    string? ClientName)
{
    /// <summary>
    /// Number of arguments before truncation, including the command name.
    /// Null when the server omits the count.
    /// </summary>
    public long? OriginalArgumentCount
    {
        get; init;
    }
}

/// <summary>A row returned by LATENCY LATEST.</summary>
public readonly record struct RespireLatencySample(
    string Event,
    DateTimeOffset Latest,
    TimeSpan LatestLatency,
    TimeSpan MaxLatency);

/// <summary>Top-level MEMORY STATS values keyed by Redis' stat names.</summary>
public sealed record RespireMemoryStats(IReadOnlyDictionary<string, RespireMemoryStatValue> Values)
{
    /// <summary>Gets a named stat, or null when absent.</summary>
    public RespireMemoryStatValue? this[string name]
        => Values.TryGetValue(name, out var value) ? value : null;
}

/// <summary>A MEMORY STATS scalar value or nested stat map.</summary>
public readonly record struct RespireMemoryStatValue(
    string? Scalar,
    IReadOnlyDictionary<string, RespireMemoryStatValue>? Children)
{
    /// <summary>Whether this value contains nested stats.</summary>
    public bool IsMap => Children is not null;

    /// <summary>Parses the scalar as an integer, or returns null.</summary>
    public long? AsInt64
        => Scalar is not null && !Scalar.EndsWith('\0')
           && long.TryParse(Scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    /// <summary>Parses the scalar as a floating-point number, or returns null.</summary>
    public double? AsDouble
        => Scalar is not null && !Scalar.EndsWith('\0')
           && double.TryParse(Scalar, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    /// <inheritdoc/>
    public override string ToString()
        => Scalar ?? (Children is null ? string.Empty : $"Map({Children.Count})");
}

/// <summary>A server role returned by Redis ROLE.</summary>
public enum RespireServerRoleKind
{
    /// <summary>An unrecognized role.</summary>
    Unknown,
    /// <summary>A writable master.</summary>
    Master,
    /// <summary>A replica of another server.</summary>
    Replica,
    /// <summary>A Sentinel monitor.</summary>
    Sentinel,
}

/// <summary>A replica row inside a master ROLE reply.</summary>
public readonly record struct RespireReplicaInfo(string Host, int Port, long ReplicationOffset);

/// <summary>The parsed ROLE reply for master, replica, and sentinel servers.</summary>
public sealed record RespireServerRole(
    RespireServerRoleKind Kind,
    string RawRole,
    long? ReplicationOffset,
    [param: SuppressMessage("Performance", "CA1819:Properties should not return arrays",
        Justification = "Response DTO retains its existing array storage without copying on access.")]
    RespireReplicaInfo[] Replicas,
    string? MasterHost,
    int? MasterPort,
    string? ReplicationState,
    long? DataReceived,
    [param: SuppressMessage("Performance", "CA1819:Properties should not return arrays",
        Justification = "Response DTO retains its existing array storage without copying on access.")]
    string[] MonitoredMasters);

/// <summary>Server administration and introspection commands.</summary>
public partial interface IRespireServerCommands
{
    /// <summary>The INFO text, optionally one section ("server", "memory", …). Redis: INFO.</summary>
    /// <remarks>On Cluster this reaches one primary chosen by keyless routing. Use <see cref="IRespireServerAllNodesCommands.InfoOnAllNodesAsync"/>
    /// for every node, or <c>OnNode</c> for one chosen node.</remarks>
    ValueTask<string> InfoAsync(string? section = null, CancellationToken cancellationToken = default);

    /// <summary>Number of keys in the current database. Redis: DBSIZE.</summary>
    ValueTask<long> DatabaseSizeAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes every key in the current database. Requires <see cref="RespireOptions.AllowAdmin"/>. Redis: FLUSHDB.</summary>
    ValueTask FlushDatabaseAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes every key in the current database with an explicit reclamation mode. Requires AllowAdmin.</summary>
    /// <remarks>The token is required to preserve calls to FlushDatabaseAsync(default). Pass default when no cancellation is needed.</remarks>
    ValueTask FlushDatabaseAsync(RespireServerFlushMode mode, CancellationToken cancellationToken);

    /// <summary>Deletes every key in every database. Requires <see cref="RespireOptions.AllowAdmin"/>. Redis: FLUSHALL.</summary>
    ValueTask FlushAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes every key in every database with an explicit reclamation mode. Requires AllowAdmin.</summary>
    /// <remarks>The token is required to preserve calls to FlushAllAsync(default). Pass default when no cancellation is needed.</remarks>
    ValueTask FlushAllAsync(RespireServerFlushMode mode, CancellationToken cancellationToken);

    /// <summary>The server's clock. Redis: TIME.</summary>
    ValueTask<DateTimeOffset> TimeAsync(CancellationToken cancellationToken = default);

    /// <summary>Connected clients parsed from CLIENT LIST.</summary>
    ValueTask<RespireServerClientInfo[]> ClientsAsync(CancellationToken cancellationToken = default);

    /// <summary>Closes a client by server client id using CLIENT KILL ID ... SKIPME yes/no.</summary>
    ValueTask<bool> KillClientAsync(
        long clientId,
        bool skipMe = true,
        CancellationToken cancellationToken = default);

    /// <summary>Slow command log entries. Redis: SLOWLOG GET [count].</summary>
    /// <param name="count">Maximum entries to return. Use -1 for all retained entries or null for the server default of ten.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    ValueTask<RespireSlowLogEntry[]> SlowLogAsync(
        long? count = null,
        CancellationToken cancellationToken = default);

    /// <summary>Clears the slow command log. Redis: SLOWLOG RESET.</summary>
    ValueTask ResetSlowLogAsync(CancellationToken cancellationToken = default);

    /// <summary>Latest latency samples. Redis: LATENCY LATEST.</summary>
    ValueTask<RespireLatencySample[]> LatestLatencyAsync(CancellationToken cancellationToken = default);

    /// <summary>Resets all latency events. Redis: LATENCY RESET.</summary>
    ValueTask<long> ResetLatencyAsync(CancellationToken cancellationToken = default);

    /// <summary>Resets one latency event. Redis: LATENCY RESET event.</summary>
    ValueTask<long> ResetLatencyAsync(string eventName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Memory used by a key, or null when the key is missing.
    /// All calls bypass the client-side cache, including exact reads with <paramref name="samples"/> set to 0.
    /// Redis: MEMORY USAGE.
    /// </summary>
    ValueTask<long?> MemoryUsageAsync(
        RespireKey key,
        long? samples = null,
        CancellationToken cancellationToken = default);

    /// <summary>Server memory counters. Redis: MEMORY STATS.</summary>
    ValueTask<RespireMemoryStats> MemoryStatsAsync(CancellationToken cancellationToken = default);

    /// <summary>The server replication role. Redis: ROLE.</summary>
    ValueTask<RespireServerRole> RoleAsync(CancellationToken cancellationToken = default);

    /// <summary>The last successful save timestamp. Redis: LASTSAVE.</summary>
    ValueTask<DateTimeOffset> LastSaveAsync(CancellationToken cancellationToken = default);

    /// <summary>Number of commands known by the server. Redis: COMMAND COUNT.</summary>
    ValueTask<long> CommandCountAsync(CancellationToken cancellationToken = default);

    /// <summary>Command names known by the server. Redis: COMMAND LIST.</summary>
    ValueTask<string[]> CommandListAsync(CancellationToken cancellationToken = default);

    /// <summary>Configuration values matching a glob pattern. Redis: CONFIG GET.</summary>
    /// <remarks>On Cluster this reaches one primary chosen by keyless routing. Use <see cref="IRespireServerAllNodesCommands.ConfigOnAllNodesAsync"/>
    /// for every node.</remarks>
    ValueTask<Dictionary<string, string>> ConfigAsync(string pattern, CancellationToken cancellationToken = default);

    /// <summary>Sets a configuration value. Requires <see cref="RespireOptions.AllowAdmin"/>. Redis: CONFIG SET.</summary>
    /// <remarks>On Cluster this changes only one primary, chosen by keyless routing. Use
    /// <see cref="IRespireServerAllNodesCommands.SetConfigOnAllNodesAsync"/> to change every node.</remarks>
    ValueTask SetConfigAsync(string name, RespireValue value, CancellationToken cancellationToken = default);
}

internal sealed partial class ServerCommands(RespireClient client) : IRespireServerCommands
{
    private static readonly ReadCommandKind DbSizeReadKind = CommandReadMetadata.Get("DBSIZE").Kind;

    public ValueTask<string> InfoAsync(string? section = null, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(section is null
            ? client.StringAsync("INFO", new Cmd(Verbs.Info), cancellationToken, observation: observation)
            : client.StringAsync("INFO", new Cmd1(Verbs.Info, section), cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<long> DatabaseSizeAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(client.Core.Cluster is null
            ? client.IntegerAsync("DBSIZE", new RawCommand(RespCommands.DbSize, DbSizeReadKind), cancellationToken, observation: observation)
            : DatabaseSizeClusterAsync(cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask FlushDatabaseAsync(CancellationToken cancellationToken = default)
        => FlushDatabaseAsync(RespireServerFlushMode.Default, cancellationToken);

    public ValueTask FlushAllAsync(CancellationToken cancellationToken = default)
        => FlushAllAsync(RespireServerFlushMode.Default, cancellationToken);

    public ValueTask<RespireServerClientInfo[]> ClientsAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireServerClientInfo[]>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ConvertAsync(
            "CLIENT LIST", new Cmd(Verbs.ClientList), cancellationToken,
            static (ServerCommands _, in RespValue value) => ParseClientList(in value), observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<bool> KillClientAsync(
        long clientId,
        bool skipMe = true,
        CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clientId);
            return owner.Attach(client.FlagAsync(
                "CLIENT KILL",
                new Cmd4(Verbs.ClientKill, "ID", clientId, "SKIPME", skipMe ? "yes" : "no"),
                cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireSlowLogEntry[]> SlowLogAsync(
        long? count = null,
        CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireSlowLogEntry[]>.Start();
        var observation = owner.Observation;

        try
        {
            if (count is < -1)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            return owner.Attach(count is { } limit
                ? ConvertAsync(
                    "SLOWLOG GET", new Cmd1(Verbs.SlowLogGet, limit), cancellationToken,
                    static (ServerCommands _, in RespValue value) => ParseSlowLog(in value), observation: observation)
                : ConvertAsync(
                    "SLOWLOG GET", new Cmd(Verbs.SlowLogGet), cancellationToken,
                    static (ServerCommands _, in RespValue value) => ParseSlowLog(in value), observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask ResetSlowLogAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(client.OkResultAsync("SLOWLOG RESET", new Cmd(Verbs.SlowLogReset), cancellationToken, observation: observation)));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireLatencySample[]> LatestLatencyAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireLatencySample[]>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ConvertAsync(
            "LATENCY LATEST", new Cmd(Verbs.LatencyLatest), cancellationToken,
            static (ServerCommands _, in RespValue value) => ParseLatencyLatest(in value), observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<long> ResetLatencyAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(client.IntegerAsync("LATENCY RESET", new Cmd(Verbs.LatencyReset), cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<long> ResetLatencyAsync(string eventName, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();
        var observation = owner.Observation;

        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
            return owner.Attach(client.IntegerAsync("LATENCY RESET", new Cmd1(Verbs.LatencyReset, eventName), cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<long?> MemoryUsageAsync(
        RespireKey key,
        long? samples = null,
        CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long?>.Start();
        var observation = owner.Observation;

        try
        {
            if (samples is < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(samples));
            }

            return owner.Attach(samples is { } sampleCount
                ? client.IntegerOrNullAsync(
                    "MEMORY USAGE",
                    new Cmd3(Verbs.MemoryUsage, client.Key(in key), "SAMPLES", sampleCount),
                    cancellationToken, observation: observation)
                : client.IntegerOrNullAsync(
                    "MEMORY USAGE",
                    new Cmd1(Verbs.MemoryUsage, client.Key(in key)),
                    cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireMemoryStats> MemoryStatsAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireMemoryStats>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ConvertAsync(
            "MEMORY STATS", new Cmd(Verbs.MemoryStats), cancellationToken,
            static (ServerCommands _, in RespValue value) => new RespireMemoryStats(ParseMemoryMap(value.AsArray())), observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireServerRole> RoleAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireServerRole>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ConvertAsync(
            "ROLE", new Cmd(Verbs.Role), cancellationToken,
            static (ServerCommands _, in RespValue value) => ParseRole(in value), observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<DateTimeOffset> LastSaveAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<DateTimeOffset>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ConvertAsync(
            "LASTSAVE", new Cmd(Verbs.LastSave), cancellationToken,
            static (ServerCommands _, in RespValue value) => FromUnixTimeSeconds(ReadInt64(in value)), observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<long> CommandCountAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(client.IntegerAsync("COMMAND COUNT", new Cmd(Verbs.CommandCount), cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<string[]> CommandListAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string[]>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(client.StringArrayAsync("COMMAND LIST", new Cmd(Verbs.CommandList), cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<long> DatabaseSizeClusterAsync(CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation = default)
        => client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, "DBSIZE", cancellationToken,
                (Server: this, Token: cancellationToken, Observation: observation),
                static s => s.Server.DatabaseSizeClusterUnhookedAsync(s.Token, s.Observation))
            : DatabaseSizeClusterUnhookedAsync(cancellationToken, observation);

    private async ValueTask<long> DatabaseSizeClusterUnhookedAsync(CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation = default)
    {

        var connections = await client.GetMasterConnectionsAsync(client.Core.Cluster!, cancellationToken, discovery: null, observation).ConfigureAwait(false);
        long total = 0;

        foreach (var connection in connections)
        {
            using var reply = await client.SendToClusterTargetAsync(
                    "DBSIZE", connection, new RawCommand(RespCommands.DbSize, DbSizeReadKind), cancellationToken,
                    observeErrors: false, observation: observation)
                .ConfigureAwait(false);
            total = checked(total + ResponseReader.Integer(in reply));
        }

        return total;
    }

    private ValueTask FlushClusterAsync(string operation, Cmd command, CancellationToken cancellationToken,
        RespireTelemetry.ErrorObservation observation = default)
        => client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, operation, cancellationToken,
                (Server: this, Operation: operation, Command: command, Token: cancellationToken, Observation: observation),
                static s => s.Server.FlushClusterUnhookedAsync(s.Operation, s.Command, s.Token, s.Observation))
            : FlushClusterUnhookedAsync(operation, command, cancellationToken, observation);

    private async ValueTask FlushClusterUnhookedAsync(
        string operation,
        Cmd command,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation = default)
    {
        // This sequential fan-out has one public result. Its targets borrow the owner
        // through conversion, and final reporting follows the mutation fence cleanup.

        var cache = client.Core.ClientCache;
        var mutationFence = cache is null ? default : cache.BeginUnknownMutation();

        try
        {
            var connections = await client.GetMasterConnectionsAsync(client.Core.Cluster!, cancellationToken, discovery: null, observation)
                .ConfigureAwait(false);

            foreach (var connection in connections)
            {
                using var reply = await client.SendToClusterTargetAsync(
                        operation, connection, new MutationCommand<Cmd>(command, mutationFence), cancellationToken,
                        observeErrors: false, observation: observation)
                    .ConfigureAwait(false);
                ResponseReader.ExpectOk(in reply);
            }
        }
        finally
        {
            if (mutationFence.IsRequired)
            {
                cache!.CompleteMutation(in mutationFence);
            }
        }
    }

    public ValueTask<DateTimeOffset> TimeAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<DateTimeOffset>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ConvertAsync(
            "TIME", new RawCommand(RespCommands.Time), cancellationToken,
            static (ServerCommands _, in RespValue value) =>
            {
                var parts = value.AsArray();
                var seconds = parts.Length > 0 ? ReadInt64(in parts[0]) : 0;
                var microseconds = parts.Length > 1 ? ReadInt64(in parts[1]) : 0;
                return FromUnixTimeSeconds(seconds).Add(FromMicroseconds(microseconds));
            }, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<Dictionary<string, string>> ConfigAsync(string pattern, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<Dictionary<string, string>>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(client.StringMapAsync("CONFIG GET", new Cmd1(Verbs.ConfigGet, pattern), cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask SetConfigAsync(string name, RespireValue value, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            EnsureAdminAllowed("CONFIG SET");
            return DispatchResponseSource.Complete(owner.Attach(client.OkResultAsync("CONFIG SET", new Cmd2(Verbs.ConfigSet, name, value), cancellationToken, observation: observation)));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private ValueTask<TResult> ConvertAsync<TCommand, TResult>(
        string operation,
        TCommand command,
        CancellationToken cancellationToken,
        ResponseConverter<ServerCommands, TResult> converter, RespireTelemetry.ErrorObservation observation = default)
        where TCommand : struct, IRespCommand
        => observation.IsEmpty
            ? client.ConvertResponseAsync(operation, command, cancellationToken, this, converter)
            : client.Core.Options.CommandHook is { } hook
                ? CommandHookScope.RunAsync(hook, operation, cancellationToken,
                    (Client: client, Operation: operation, Command: command, Token: cancellationToken,
                        State: this, Converter: converter, Observation: observation),
                    static s => s.Client.ConvertUnobservedResponseAsync(s.Operation, s.Command, s.Token,
                        s.State, s.Converter, s.Observation))
                : client.ConvertUnobservedResponseAsync(operation, command, cancellationToken, this, converter, observation);

    internal static RespireServerClientInfo[] ParseClientList(in RespValue value)
    {
        var text = value.AsString();

        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var clients = new RespireServerClientInfo[lines.Length];

        for (var i = 0; i < lines.Length; i++)
        {
            var attributes = ParseClientAttributes(lines[i]);
            clients[i] = new RespireServerClientInfo(
                ReadAttributeInt64(attributes, "id"),
                ReadAttributeString(attributes, "addr") ?? string.Empty,
                ReadAttributeString(attributes, "name"),
                ToInt32(ReadAttributeInt64(attributes, "db")),
                ReadAttributeString(attributes, "flags") ?? string.Empty,
                ReadAttributeString(attributes, "cmd") ?? string.Empty,
                ReadAttributeString(attributes, "user"),
                ReadAttributeInt64(attributes, "age"),
                ReadAttributeInt64(attributes, "idle"),
                attributes);
        }

        return clients;
    }

    private static Dictionary<string, string> ParseClientAttributes(string line)
    {
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var attributes = new Dictionary<string, string>(fields.Length, StringComparer.Ordinal);

        foreach (var field in fields)
        {
            var separator = field.IndexOf('=');

            if (separator <= 0)
            {
                continue;
            }

            attributes[field[..separator]] = field[(separator + 1)..];
        }

        return attributes;
    }

    private static RespireSlowLogEntry[] ParseSlowLog(in RespValue value)
    {
        var entries = value.AsArray();

        if (entries.Length == 0)
        {
            return [];
        }

        var result = new RespireSlowLogEntry[entries.Length];

        for (var i = 0; i < entries.Length; i++)
        {
            var parts = entries[i].AsArray();
            result[i] = new RespireSlowLogEntry(
                parts.Length > 0 ? ReadInt64(in parts[0]) : 0,
                parts.Length > 1 ? FromUnixTimeSeconds(ReadInt64(in parts[1])) : DateTimeOffset.UnixEpoch,
                parts.Length > 2 ? FromMicroseconds(ReadInt64(in parts[2])) : TimeSpan.Zero,
                parts.Length > 3 ? ParseStringArray(in parts[3]) : [],
                parts.Length > 4 ? ReadOptionalString(in parts[4]) : null,
                parts.Length > 5 ? ReadOptionalString(in parts[5]) : null)
            {
                OriginalArgumentCount = parts.Length > 6 && parts[6].Type == RespireDataType.Integer
                    ? parts[6].AsInteger()
                    : null,
            };
        }

        return result;
    }

    private static RespireLatencySample[] ParseLatencyLatest(in RespValue value)
    {
        var entries = value.AsArray();

        if (entries.Length == 0)
        {
            return [];
        }

        var result = new RespireLatencySample[entries.Length];

        for (var i = 0; i < entries.Length; i++)
        {
            var parts = entries[i].AsArray();
            result[i] = new RespireLatencySample(
                parts.Length > 0 ? parts[0].AsString() : string.Empty,
                parts.Length > 1 ? FromUnixTimeSeconds(ReadInt64(in parts[1])) : DateTimeOffset.UnixEpoch,
                parts.Length > 2 ? FromMilliseconds(ReadInt64(in parts[2])) : TimeSpan.Zero,
                parts.Length > 3 ? FromMilliseconds(ReadInt64(in parts[3])) : TimeSpan.Zero);
        }

        return result;
    }

    private static Dictionary<string, RespireMemoryStatValue> ParseMemoryMap(ReadOnlySpan<RespValue> elements)
    {
        var result = new Dictionary<string, RespireMemoryStatValue>(elements.Length / 2, StringComparer.Ordinal);

        for (var i = 0; i + 1 < elements.Length; i += 2)
        {
            result[elements[i].AsString()] = ParseMemoryValue(in elements[i + 1]);
        }

        return result;
    }

    private static RespireMemoryStatValue ParseMemoryValue(in RespValue value)
        => value.Type is RespireDataType.Array or RespireDataType.Map
            ? new RespireMemoryStatValue(null, ParseMemoryMap(value.AsArray()))
            : new RespireMemoryStatValue(ReadScalarString(in value), null);

    private static RespireServerRole ParseRole(in RespValue value)
    {
        var parts = value.AsArray();

        if (parts.Length == 0)
        {
            return new RespireServerRole(
                RespireServerRoleKind.Unknown, string.Empty, null, [], null, null, null, null, []);
        }

        var rawRole = parts[0].AsString();

        if (rawRole.Equals("master", StringComparison.OrdinalIgnoreCase))
        {
            return new RespireServerRole(
                RespireServerRoleKind.Master,
                rawRole,
                parts.Length > 1 ? ReadInt64(in parts[1]) : null,
                parts.Length > 2 ? ParseReplicas(in parts[2]) : [],
                null,
                null,
                null,
                null,
                []);
        }

        if (rawRole.Equals("slave", StringComparison.OrdinalIgnoreCase)
            || rawRole.Equals("replica", StringComparison.OrdinalIgnoreCase))
        {
            return new RespireServerRole(
                RespireServerRoleKind.Replica,
                rawRole,
                null,
                [],
                parts.Length > 1 ? ReadOptionalString(in parts[1]) : null,
                parts.Length > 2 ? ToInt32(ReadInt64(in parts[2])) : null,
                parts.Length > 3 ? ReadOptionalString(in parts[3]) : null,
                parts.Length > 4 ? ReadInt64(in parts[4]) : null,
                []);
        }

        if (rawRole.Equals("sentinel", StringComparison.OrdinalIgnoreCase))
        {
            return new RespireServerRole(
                RespireServerRoleKind.Sentinel,
                rawRole,
                null,
                [],
                null,
                null,
                null,
                null,
                parts.Length > 1 ? ParseStringArray(in parts[1]) : []);
        }

        return new RespireServerRole(
            RespireServerRoleKind.Unknown, rawRole, null, [], null, null, null, null, []);
    }

    private static RespireReplicaInfo[] ParseReplicas(in RespValue value)
    {
        var entries = value.AsArray();

        if (entries.Length == 0)
        {
            return [];
        }

        var replicas = new List<RespireReplicaInfo>(entries.Length);

        foreach (var entry in entries)
        {
            var parts = entry.AsArray();

            if (parts.Length < 3)
            {
                continue;
            }

            replicas.Add(new RespireReplicaInfo(
                parts[0].AsString(),
                ToInt32(ReadInt64(in parts[1])),
                ReadInt64(in parts[2])));
        }

        return replicas.ToArray();
    }

    private static string[] ParseStringArray(in RespValue value)
    {
        var elements = value.AsArray();

        if (elements.Length == 0)
        {
            return value.Type is RespireDataType.Array or RespireDataType.Set ? [] : [value.AsString()];
        }

        var result = new string[elements.Length];

        for (var i = 0; i < elements.Length; i++)
        {
            result[i] = elements[i].AsString();
        }

        return result;
    }

    private static string? ReadAttributeString(Dictionary<string, string> attributes, string name)
        => attributes.TryGetValue(name, out var value) && value.Length > 0 ? value : null;

    private static long ReadAttributeInt64(Dictionary<string, string> attributes, string name)
        => attributes.TryGetValue(name, out var value)
           && !value.EndsWith('\0')
           && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    private static long ReadInt64(in RespValue value)
    {
        if (value.Type == RespireDataType.Integer)
        {
            return value.AsInteger();
        }

        // Both integer and floating-point parsing accept trailing NULs.
        var text = value.AsString();

        if (text.EndsWith('\0'))
        {
            return 0;
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
            return integer;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? (long)number
            : 0;
    }

    private static string? ReadOptionalString(in RespValue value)
    {
        if (value.IsNull)
        {
            return null;
        }

        var text = value.AsString();
        return text.Length == 0 ? null : text;
    }

    private static string? ReadScalarString(in RespValue value) => value.Type switch
    {
        RespireDataType.Null => null,
        RespireDataType.Integer => value.AsInteger().ToString(CultureInfo.InvariantCulture),
        RespireDataType.Double => value.AsDouble().ToString(CultureInfo.InvariantCulture),
        RespireDataType.Boolean => value.AsBoolean() ? "true" : "false",
        _ => value.AsString(),
    };

    private static DateTimeOffset FromUnixTimeSeconds(long seconds)
    {
        if (seconds <= DateTimeOffset.MinValue.ToUnixTimeSeconds())
        {
            return DateTimeOffset.MinValue;
        }

        if (seconds >= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return DateTimeOffset.MaxValue;
        }

        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    private static TimeSpan FromMicroseconds(long microseconds)
        => FromTicksSaturating(microseconds, TimeSpan.TicksPerMicrosecond);

    private static TimeSpan FromMilliseconds(long milliseconds)
        => FromTicksSaturating(milliseconds, TimeSpan.TicksPerMillisecond);

    private static TimeSpan FromTicksSaturating(long value, long ticksPerUnit)
    {
        if (value > long.MaxValue / ticksPerUnit)
        {
            return TimeSpan.MaxValue;
        }

        if (value < long.MinValue / ticksPerUnit)
        {
            return TimeSpan.MinValue;
        }

        return TimeSpan.FromTicks(value * ticksPerUnit);
    }

    private static int ToInt32(long value)
        => value > int.MaxValue ? int.MaxValue : value < int.MinValue ? int.MinValue : (int)value;

    private void EnsureAdminAllowed(string operation)
        => EnsureAdminAllowed(client, operation);

    internal static void EnsureAdminAllowed(RespireClient client, string operation)
    {
        if (!client.Core.Options.AllowAdmin)
        {
            throw new NotSupportedException(
                $"{operation} is disabled by default because it is an administrative command. " +
                $"Set {nameof(RespireOptions)}.{nameof(RespireOptions.AllowAdmin)} to true to enable it.");
        }
    }
}

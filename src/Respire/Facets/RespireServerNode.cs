using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire;

/// <summary>Explicit node targeting for server administration.</summary>
public static class RespireServerNodeExtensions
{
    /// <summary>Creates a node handle without connecting or discovering topology.</summary>
    /// <remarks>Supported by Respire's server facet. Third-party implementations can provide their own extension.
    /// Each operation uses an independent, short-lived connection to this endpoint. Mutations require AllowAdmin.
    /// The endpoint is never replaced by routing, failover, redirects, or replay.</remarks>
    public static RespireServerNode OnNode(this IRespireServerCommands server, RespireEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server is ServerCommands commands ? commands.CreateNode(endpoint)
            : throw new NotSupportedException("Explicit node targeting requires Respire's server facet.");
    }
}

/// <summary>Typed server operations at one explicitly selected physical endpoint.</summary>
/// <remarks>Uses the client's authentication, TLS, timeouts, protocol, and database. Key arguments and returned keys
/// are physical server keys: key prefixes on client views are not applied. BUSY controls use RESP2 and database zero
/// without setup commands other than authentication. The handle owns no persistent socket and follows client disposal.</remarks>
public sealed partial class RespireServerNode
{
    private readonly RespireClient _client;

    internal RespireServerNode(RespireClient client, RespireEndpoint endpoint)
    {
        ValidateEndpoint(endpoint, allowUnixSocket: true);

        if (endpoint.Port == 0 && client.Core.Options.UseTls)
        {
            throw new ArgumentException("Unix sockets cannot use TLS.", nameof(endpoint));
        }

        _client = client;
        Endpoint = endpoint;
    }

    /// <summary>The exact endpoint used by every operation.</summary>
    public RespireEndpoint Endpoint
    {
        get;
    }

    /// <summary>Generates an owned hexadecimal password. Bits must be 1 through 1024; default is 256. Redis: ACL GENPASS.</summary>
    public ValueTask<string> AclGeneratePasswordAsync(int? bits = null, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string>.Start();
        var observation = owner.Observation;

        try
        {
            if (bits is < 1 or > 1024)
            {
                throw new ArgumentOutOfRangeException(nameof(bits));
            }

            return owner.Attach(ExecuteAsync("ACL GENPASS", bits is { } count ? [count] : [], ServerDiagnosticsParser.Text, cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Lists owned binary ACL usernames. Redis: ACL USERS.</summary>
    public ValueTask<byte[][]> AclUsersAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<byte[][]>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ExecuteAsync("ACL USERS", [], AclParser.ByteStrings, cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Replaces ACL state from the configured aclfile. Requires AllowAdmin. Redis: ACL LOAD.</summary>
    public ValueTask AclLoadAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("ACL LOAD", [], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Writes current ACL state to the configured aclfile. Requires AllowAdmin. Redis: ACL SAVE.</summary>
    public ValueTask AclSaveAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("ACL SAVE", [], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Writes SHUTDOWN to a dedicated control socket. Requires AllowAdmin.</summary>
    /// <remarks>Completion confirms only the local socket write, not server acceptance or shutdown. Redis sends no
    /// success reply; server-side errors are not observed by this request API. Verify shutdown independently.
    /// Cancellation or transport failure after submission has an ambiguous outcome. The request is never replayed.</remarks>
    public ValueTask SendShutdownAsync(RespireShutdownOptions? options = null, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            options ??= new();
            var arguments = new List<RespireValue>(3);

            switch (options.SaveMode)
            {
                case RespireShutdownSaveMode.Default:
                    break;
                case RespireShutdownSaveMode.Save:
                    arguments.Add("SAVE");
                    break;
                case RespireShutdownSaveMode.NoSave:
                    arguments.Add("NOSAVE");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(options));
            }

            if (options.Now)
            {
                arguments.Add("NOW");
            }

            if (options.Force)
            {
                arguments.Add("FORCE");
            }

            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(ShutdownWriteAsync(arguments.ToArray(), cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Aborts an in-progress shutdown and awaits OK. Requires AllowAdmin and Redis 7.0 or later.</summary>
    public ValueTask AbortShutdownAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("SHUTDOWN", ["ABORT"], cancellationToken, NodeCallKind.ControlMutation, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Starts coordinated FAILOVER. Requires AllowAdmin and Redis 6.2 or later.</summary>
    public ValueTask FailoverAsync(RespireFailoverOptions? options = null, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            options ??= new();

            if (options.Force && (options.Target is null || options.Timeout is null))
            {
                throw new ArgumentException("Forced failover requires Target and Timeout.", nameof(options));
            }

            var arguments = new List<RespireValue>(6);

            if (options.Target is { } target)
            {
                ValidateEndpoint(target, allowUnixSocket: false);
                arguments.Add("TO");
                arguments.Add(target.Host);
                arguments.Add(target.Port);

                if (options.Force)
                {
                    arguments.Add("FORCE");
                }
            }

            if (options.Timeout is { } timeout)
            {
                arguments.Add("TIMEOUT");
                arguments.Add(Milliseconds(timeout, nameof(options)));
            }

            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("FAILOVER", arguments.ToArray(), cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Aborts coordinated FAILOVER. Requires AllowAdmin. Aborting can leave inconsistent replication state.</summary>
    public ValueTask AbortFailoverAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("FAILOVER", ["ABORT"], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Configures replication from a TCP primary. Requires AllowAdmin. Redis: REPLICAOF host port.</summary>
    public ValueTask ReplicaOfAsync(RespireEndpoint primary, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            ValidateEndpoint(primary, allowUnixSocket: false);
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("REPLICAOF", [primary.Host, primary.Port], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Promotes this node to a primary. Requires AllowAdmin. Redis: REPLICAOF NO ONE.</summary>
    public ValueTask PromoteToPrimaryAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("REPLICAOF", ["NO", "ONE"], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Swaps two database contents. Requires AllowAdmin. Redis: SWAPDB.</summary>
    public ValueTask SwapDatabasesAsync(int first, int second, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            ArgumentOutOfRangeException.ThrowIfNegative(first);
            ArgumentOutOfRangeException.ThrowIfNegative(second);
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("SWAPDB", [first, second], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Loads a module from a server-side path. Requires AllowAdmin. Redis: MODULE LOAD.</summary>
    public ValueTask ModuleLoadAsync(string path, ReadOnlySpan<RespireValue> arguments, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("MODULE LOAD", Prepend(path, arguments), cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Loads a module with CONFIG pairs and ARGS. Requires AllowAdmin and Redis 7.0 or later. Redis: MODULE LOADEX.</summary>
    public ValueTask ModuleLoadExtendedAsync(string path, ReadOnlySpan<KeyValuePair<string, RespireValue>> configuration,
        ReadOnlySpan<RespireValue> arguments, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            var tokens = new List<RespireValue>(1 + configuration.Length * 3 + arguments.Length + 1) { path };

            foreach (var pair in configuration)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(pair.Key, nameof(configuration));
                tokens.Add("CONFIG");
                tokens.Add(pair.Key);
                tokens.Add(Snapshot(pair.Value, nameof(configuration)));
            }

            if (!arguments.IsEmpty)
            {
                tokens.Add("ARGS");

                foreach (var argument in arguments)
                {
                    tokens.Add(Snapshot(argument, nameof(arguments)));
                }
            }

            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("MODULE LOADEX", tokens.ToArray(), cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Unloads a named module. Requires AllowAdmin. Redis: MODULE UNLOAD.</summary>
    public ValueTask ModuleUnloadAsync(string name, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("MODULE UNLOAD", [name], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Returns owned allocator diagnostic text. Redis: MEMORY MALLOC-STATS.</summary>
    public ValueTask<string> MemoryMallocStatsAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ExecuteAsync("MEMORY MALLOC-STATS", [], ServerDiagnosticsParser.Text, cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Returns an owned ASCII latency graph for an existing event. Redis: LATENCY GRAPH.</summary>
    public ValueTask<string> LatencyGraphAsync(string eventName, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string>.Start();
        var observation = owner.Observation;

        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
            return owner.Attach(ExecuteAsync("LATENCY GRAPH", [eventName], ServerDiagnosticsParser.Text, cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Extracts owned physical binary keys and flags from a command invocation. Redis 7.0 or later.</summary>
    public ValueTask<RespireCommandKeyFlags[]> CommandGetKeysAndFlagsAsync(RespireCommand command,
        ReadOnlySpan<RespireValue> arguments, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireCommandKeyFlags[]>.Start();
        var observation = owner.Observation;

        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(command.Name, nameof(command));
            var words = command.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var tokens = new RespireValue[words.Length + arguments.Length];

            for (var index = 0; index < words.Length; index++)
            {
                tokens[index] = words[index];
            }

            for (var index = 0; index < arguments.Length; index++)
            {
                tokens[words.Length + index] = Snapshot(arguments[index], nameof(arguments));
            }

            return owner.Attach(ExecuteAsync("COMMAND GETKEYSANDFLAGS", tokens, ServerNodeParser.KeysAndFlags, cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Kills a read-only BUSY script on an independent control connection. Requires AllowAdmin. Redis: SCRIPT KILL.</summary>
    /// <remarks>Redis rejects killing a script that has written data. Server errors, including NOTBUSY and UNKILLABLE, propagate.</remarks>
    public ValueTask ScriptKillAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("SCRIPT KILL", [], cancellationToken, NodeCallKind.ControlMutation, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Kills a read-only BUSY function on an independent control connection. Requires AllowAdmin and Redis 7.0 or later.</summary>
    public ValueTask FunctionKillAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("FUNCTION KILL", [], cancellationToken, NodeCallKind.ControlMutation, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Starts an incremental backup. Requires AllowAdmin and Redis 8.10 or later. Redis: BACKUP START.</summary>
    public ValueTask BackupStartAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("BACKUP START", [], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Seals an incremental backup. Requires AllowAdmin and Redis 8.10 or later. Redis: BACKUP SEAL.</summary>
    public ValueTask BackupSealAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("BACKUP SEAL", [], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Aborts an incremental backup. Requires AllowAdmin and Redis 8.10 or later. Redis: BACKUP ABORT.</summary>
    public ValueTask BackupAbortAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("BACKUP ABORT", [], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Deletes backup artifacts. Requires AllowAdmin and Redis 8.10 or later. Redis: BACKUP CLEANUP.</summary>
    public ValueTask BackupCleanupAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<bool>.Start();
        var observation = owner.Observation;

        try
        {
            return DispatchResponseSource.Complete(owner.Attach(DispatchResponseSource.Await(MutationAsync("BACKUP CLEANUP", [], cancellationToken, observation: observation))));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Returns owned backup state. Redis 8.10 or later. Redis: BACKUP STATUS.</summary>
    public ValueTask<RespireBackupStatus> BackupStatusAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireBackupStatus>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ExecuteAsync("BACKUP STATUS", [], ServerNodeParser.BackupStatus, cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Lists owned immutable backup file paths. Redis 8.10 or later. Redis: BACKUP LIST.</summary>
    public ValueTask<string[]> BackupListAsync(CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<string[]>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ExecuteAsync("BACKUP LIST", [], AclParser.Strings, cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Sends a raw command to this endpoint and returns its reply. The result uses GC-owned storage.</summary>
    /// <remarks>Each argument is one token, sent unchanged: key prefixes are not applied and nothing is routed by key.
    /// Like <c>ExecuteAsync</c> on the client, raw commands do not check AllowAdmin. A server error reply throws.
    /// Commands that need connection affinity, such as WATCH or SUBSCRIBE, and blocking commands, such as BLPOP or XREAD with BLOCK,
    /// are rejected.</remarks>
    public ValueTask<RespireResult> ExecuteAsync(RespireCommand command, ReadOnlySpan<RespireValue> arguments = default, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireResult>.Start();
        var observation = owner.Observation;

        try
        {
            var words = ServerCommands.ValidateNodeCommand(command, arguments, nameof(command), out var operation, out var firstArgumentIndex);
            // Classify before I/O so a command that the client cache cannot fence fails without being sent.
            var raw = ServerCommands.CreateRawNodeCommand(command, words, operation, firstArgumentIndex,
                ServerCommands.SnapshotNodeArguments(arguments, nameof(arguments)), _client.Core.ClientCache is not null, out var scope);

            return owner.Attach(WithNodeConnectionAsync(operation, NodeCallKind.Raw,
                (Client: _client, Operation: operation, Command: raw, Serializer: _client.Core.Options.Serializer),
                static async (connection, state, token, fence, observation) =>
                {
                    using var reply = await state.Client.SendOnPinnedConnectionAsync(state.Operation, connection,
                        new MutationCommand<DynamicCommand>(state.Command, fence), token, observation).ConfigureAwait(false);
                    return RespireResult.CreateOwned(in reply, state.Serializer);
                }, cancellationToken, observation: observation, rawScope: scope));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Returns physical binary keys matching a pattern. Redis: KEYS.</summary>
    /// <remarks>Debugging only: KEYS scans the entire database and blocks the server. Use IRespireKeyCommands.ScanAsync for production iteration.</remarks>
    public ValueTask<byte[][]> KeysAsync(RespireValue pattern, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<byte[][]>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(ExecuteAsync("KEYS", [Snapshot(pattern, nameof(pattern))], AclParser.ByteStrings, cancellationToken, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>Migrates one physical source key to a TCP destination. Requires AllowAdmin. Redis: MIGRATE.</summary>
    public ValueTask<RespireMigrateResult> MigrateAsync(RespireEndpoint destination, RespireKey key,
        int database, TimeSpan timeout, RespireMigrateOptions? options = null, CancellationToken cancellationToken = default)
        => MigrateAsync(destination, [key], database, timeout, options, cancellationToken);

    /// <summary>Migrates physical source keys to a TCP destination. Requires AllowAdmin. Redis: MIGRATE.</summary>
    /// <remarks>Keys are snapshotted before I/O. Timeout is the positive server-side maximum idle transfer time,
    /// not an overall transfer deadline. The client's CommandTimeout and caller cancellation apply independently;
    /// configure them for the entire expected transfer duration. RespireMigrateOptions.CommandTimeout can override
    /// the client response budget for this call without changing the shared client's timeout.
    /// COPY/REPLACE and destination authentication are optional. Errors, cancellation, and disconnects can leave keys at either server;
    /// this method never redirects or replays. Reconcile both servers before retrying an ambiguous transfer.</remarks>
    public ValueTask<RespireMigrateResult> MigrateAsync(RespireEndpoint destination, ReadOnlySpan<RespireKey> keys,
        int database, TimeSpan timeout, RespireMigrateOptions? options = null, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireMigrateResult>.Start();
        var observation = owner.Observation;

        try
        {
            ValidateEndpoint(destination, allowUnixSocket: false);
            ArgumentOutOfRangeException.ThrowIfNegative(database);

            if (keys.IsEmpty)
            {
                throw new ArgumentException("At least one key is required.", nameof(keys));
            }

            options ??= new();

            if (options.CommandTimeout is { } commandTimeout && commandTimeout < TimeSpan.FromMilliseconds(1))
            {
                throw new ArgumentOutOfRangeException(nameof(options), "MIGRATE CommandTimeout must be at least one millisecond.");
            }

            if (options.Username is not null && options.Password is null)
            {
                throw new ArgumentException("Destination username requires a password.", nameof(options));
            }

            var tokens = new List<RespireValue>(keys.Length + 12)
            { destination.Host, destination.Port, "", database, Milliseconds(timeout, nameof(timeout)) };

            if (options.Copy)
            {
                tokens.Add("COPY");
            }

            if (options.Replace)
            {
                tokens.Add("REPLACE");
            }

            if (options.Password is { } password)
            {
                tokens.Add(options.Username is null ? "AUTH" : "AUTH2");

                if (options.Username is { } username)
                {
                    tokens.Add(username);
                }

                tokens.Add(password);
            }

            tokens.Add("KEYS");

            foreach (var key in keys)
            {
                tokens.Add(key.AsValue().Snapshot());
            }

            return owner.Attach(ExecuteAsync("MIGRATE", tokens.ToArray(), ServerNodeParser.Migration, cancellationToken, NodeCallKind.Mutation,
                commandTimeout: options.CommandTimeout, observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    private delegate T ReplyParser<T>(in RespValue reply);

    private enum NodeCallKind
    {
        Read,
        Mutation,
        ControlMutation,
        // A caller-supplied command: no admin check, fenced by its client-cache classification.
        Raw
    }

    private ValueTask<T> ExecuteAsync<T>(string operation, RespireValue[] arguments, ReplyParser<T> parser,
        CancellationToken cancellationToken, NodeCallKind callKind = NodeCallKind.Read,
        TimeSpan? commandTimeout = null, RespireTelemetry.ErrorObservation observation = default)
        => WithNodeConnectionAsync(operation, callKind,
            (Client: _client, Operation: operation, Arguments: arguments, Parser: parser, ReadOnly: callKind == NodeCallKind.Read),
            static async (connection, state, token, fence, observation) =>
            {
                var command = ReadOnlyCommand<CmdN>.ForNodeRead(new CmdN(new Verb(-1, state.Operation), state.Arguments), state.ReadOnly);
                using var reply = await state.Client.SendOnPinnedConnectionAsync(state.Operation, connection,
                    new MutationCommand<ReadOnlyCommand<CmdN>>(command, fence), token, observation).ConfigureAwait(false);
                return state.Parser(in reply);
            }, cancellationToken, commandTimeout, observation: observation);

    private ValueTask<T> WithNodeConnectionAsync<TState, T>(string operation, NodeCallKind callKind,
        TState state, Func<RespireConnection, TState, CancellationToken, ClientSideCacheCoordinator.MutationFence,
            RespireTelemetry.ErrorObservation, ValueTask<T>> execute,
        CancellationToken cancellationToken, TimeSpan? commandTimeout = null, RespireTelemetry.ErrorObservation observation = default,
        ClientSideCacheCoordinator.MutationScope rawScope = default)
        => _client.Core.Options.CommandHook is { } hook
            ? CommandHookScope.RunAsync(hook, operation, cancellationToken,
                (Node: this, Operation: operation, Kind: callKind, State: state, Execute: execute,
                    Token: cancellationToken, Timeout: commandTimeout, Observation: observation, Scope: rawScope),
                static s => s.Node.WithNodeConnectionUnhookedAsync(s.Operation, s.Kind, s.State,
                    s.Execute, s.Token, s.Timeout, s.Observation, s.Scope),
                static s =>
                {
                    if (s.Kind is NodeCallKind.Mutation or NodeCallKind.ControlMutation)
                    {
                        ServerCommands.EnsureAdminAllowed(s.Node._client, s.Operation);
                    }

                    return s.Operation;
                })
            : WithNodeConnectionUnhookedAsync(operation, callKind, state, execute,
                cancellationToken, commandTimeout, observation, rawScope);

    private async ValueTask<T> WithNodeConnectionUnhookedAsync<TState, T>(string operation, NodeCallKind callKind,
        TState state, Func<RespireConnection, TState, CancellationToken, ClientSideCacheCoordinator.MutationFence,
            RespireTelemetry.ErrorObservation, ValueTask<T>> execute,
        CancellationToken cancellationToken, TimeSpan? commandTimeout = null, RespireTelemetry.ErrorObservation observation = default,
        ClientSideCacheCoordinator.MutationScope rawScope = default)
    {
        if (observation.IsEmpty)
        {
            return await DispatchResponseSource<T>.Run(
                (Node: this, Operation: operation, Kind: callKind, State: state, Execute: execute,
                    Token: cancellationToken, Timeout: commandTimeout, Scope: rawScope),
                static (call, owner) => call.Node.WithNodeConnectionUnhookedAsync(call.Operation, call.Kind,
                    call.State, call.Execute, call.Token, call.Timeout, owner, call.Scope)).ConfigureAwait(false);
        }

        try
        {
            var mutation = callKind is NodeCallKind.Mutation or NodeCallKind.ControlMutation;

            if (mutation)
            {
                ServerCommands.EnsureAdminAllowed(_client, operation);
            }

            ObjectDisposedException.ThrowIf(_client.Core.Disposed, _client);
            cancellationToken.ThrowIfCancellationRequested();
            var cache = mutation || callKind == NodeCallKind.Raw ? _client.Core.ClientCache : null;
            var fence = cache is null ? default
                : callKind == NodeCallKind.Raw ? rawScope.Begin(cache) : cache.BeginUnknownMutation();
            DedicatedConnectionPool? pool = null;

            try
            {
                pool = _client.Core.CreateServerPool(Endpoint,
                    controlConnection: callKind == NodeCallKind.ControlMutation, commandTimeout: commandTimeout);
                var connection = await pool.RentAsync(cancellationToken).ConfigureAwait(false);
                return await execute(connection, state, cancellationToken, fence, observation).ConfigureAwait(false);
            }
            finally
            {
                // Explicit-node commands retain conservative completion work. Disposing this
                // operation's pool drains its native owners before the outer fence can leave.
                try
                {
                    if (pool is not null)
                    {
                        await _client.Core.ReleaseServerPoolAsync(pool).ConfigureAwait(false);
                    }
                }
                finally { if (fence.IsRequired) { cache!.CompleteMutation(in fence); } }
            }
        }
        catch (Exception error)
        {
            // The physical send borrows this owner. Report only after parsing and cleanup.
            observation.Final(error);
            throw;
        }
    }

    private async ValueTask MutationAsync(string operation, RespireValue[] arguments, CancellationToken cancellationToken,
        NodeCallKind callKind = NodeCallKind.Mutation, RespireTelemetry.ErrorObservation observation = default)
        => _ = await ExecuteAsync(operation, arguments, ServerNodeParser.Ok, cancellationToken, callKind, observation: observation).ConfigureAwait(false);

    private async ValueTask ShutdownWriteAsync(RespireValue[] arguments, CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation = default)
        => _ = await WithNodeConnectionAsync("SHUTDOWN", NodeCallKind.ControlMutation, arguments,
            static async (connection, tokens, token, fence, observation) =>
            {
                await connection.SendFireAndForgetAsync(new MutationCommand<CmdN>(new CmdN(new Verb(-1, "SHUTDOWN"), tokens), fence),
                    token, "SHUTDOWN", observation: observation).ConfigureAwait(false);
                return true;
            }, cancellationToken, observation: observation).ConfigureAwait(false);

    // Migration route families still report their synchronous preflight independently.
    private static void RecordPreflightFailure(Exception error) => RespireTelemetry.RecordError(error, internallyHandled: false);

    private static RespireValue Snapshot(RespireValue value, string name)
    {
        RespireValue.ThrowIfNull(value, name);
        return value.Snapshot();
    }

    private static RespireValue[] Prepend(string first, ReadOnlySpan<RespireValue> rest)
    {
        var result = new RespireValue[rest.Length + 1];
        result[0] = first;

        for (var index = 0; index < rest.Length; index++)
        {
            result[index + 1] = Snapshot(rest[index], nameof(rest));
        }

        return result;
    }

    private static long Milliseconds(TimeSpan timeout, string name)
    {
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(name, "Timeout must be positive.");
        }
        // Round up so a sub-millisecond positive timeout never means Redis' unbounded zero.
        return timeout.Ticks / TimeSpan.TicksPerMillisecond + (timeout.Ticks % TimeSpan.TicksPerMillisecond == 0 ? 0 : 1);
    }

    private static void ValidateEndpoint(RespireEndpoint endpoint, bool allowUnixSocket)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.Host, nameof(endpoint));

        if (allowUnixSocket && endpoint.Port == 0 && RespireEndpoint.IsValidUnixPath(endpoint.Host))
        {
            return;
        }

        if (endpoint.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(endpoint), "A TCP endpoint requires port 1 through 65535.");
        }
    }
}

using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;
using Respire.Serialization;

namespace Respire;

/// <summary>Optional capability that reads INFO and configuration, changes configuration, and sends raw commands on every discovered node.</summary>
/// <remarks>
/// The built-in <see cref="IRespireClient.Server"/> facet implements this interface. Check for it explicitly:
/// <c>if (redis.Server is IRespireServerAllNodesCommands server)</c>. A decorator of
/// <see cref="IRespireServerCommands"/> that should expose these calls must implement this interface and forward
/// to the wrapped facet.
/// </remarks>
public interface IRespireServerAllNodesCommands
{
    /// <summary>Returns the INFO text, optionally one section, separately from each discovered node, including replicas. Redis: INFO.</summary>
    /// <remarks>Standalone returns one result. Cancellation during discovery throws. After discovery, failures and
    /// cancellation are per-node results. Inspect every result.</remarks>
    ValueTask<RespireServerResult<string>[]> InfoOnAllNodesAsync(string? section = null, CancellationToken cancellationToken = default);

    /// <summary>Returns configuration values matching a glob pattern separately from each discovered node. Redis: CONFIG GET.</summary>
    /// <remarks>See <see cref="InfoOnAllNodesAsync"/> for failure semantics.</remarks>
    ValueTask<RespireServerResult<Dictionary<string, string>>[]> ConfigOnAllNodesAsync(string pattern, CancellationToken cancellationToken = default);

    /// <summary>Sets a configuration value on each discovered node, including replicas. Requires AllowAdmin; true means OK on that node. Redis: CONFIG SET.</summary>
    /// <remarks>Partial success is possible: changes are not atomic across nodes and are not rolled back.
    /// See <see cref="InfoOnAllNodesAsync"/> for failure semantics.</remarks>
    ValueTask<RespireServerResult<bool>[]> SetConfigOnAllNodesAsync(string name, RespireValue value, CancellationToken cancellationToken = default);

    /// <summary>Sends a raw command separately to each discovered node, including replicas, and returns each reply.</summary>
    /// <remarks>Each argument is one token, sent unchanged: key prefixes are not applied and nothing is routed by key.
    /// Like <c>ExecuteAsync</c>, raw commands do not check AllowAdmin. A server error reply is that node's failure.
    /// Commands that need connection affinity, such as WATCH or SUBSCRIBE, and blocking commands, such as BLPOP or XREAD with BLOCK,
    /// are rejected. Results use GC-owned storage.
    /// See <see cref="InfoOnAllNodesAsync"/> for failure semantics.</remarks>
    ValueTask<RespireServerResult<RespireResult>[]> ExecuteOnAllNodesAsync(RespireCommand command, ReadOnlySpan<RespireValue> arguments = default, CancellationToken cancellationToken = default);
}

internal sealed partial class ServerCommands : IRespireServerAllNodesCommands
{
    private IRespireSerializer Serializer => client.Core.Options.Serializer;

    public ValueTask<RespireServerResult<string>[]> InfoOnAllNodesAsync(string? section = null, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireServerResult<string>[]>.Start();
        var observation = owner.Observation;

        try
        {
            return owner.Attach(section is null
                ? FanOutAsync("INFO", new Cmd(Verbs.Info), cancellationToken,
                    static (ServerCommands _, in RespValue value) => ResponseReader.String(in value), observation: observation)
                : FanOutAsync("INFO", new Cmd1(Verbs.Info, section), cancellationToken,
                    static (ServerCommands _, in RespValue value) => ResponseReader.String(in value), observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireServerResult<Dictionary<string, string>>[]> ConfigOnAllNodesAsync(string pattern, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireServerResult<Dictionary<string, string>>[]>.Start();
        var observation = owner.Observation;

        try
        {
            ArgumentNullException.ThrowIfNull(pattern);
            return owner.Attach(FanOutAsync("CONFIG GET", new Cmd1(Verbs.ConfigGet, pattern), cancellationToken,
                static (ServerCommands _, in RespValue value) => ResponseReader.StringMap(in value), observation: observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireServerResult<bool>[]> SetConfigOnAllNodesAsync(string name, RespireValue value, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireServerResult<bool>[]>.Start();

        try
        {
            ArgumentNullException.ThrowIfNull(name);
            RespireValue.ThrowIfNull(value, nameof(value));

            return owner.Attach(ExecuteCallOnAllNodesAsync(new ServerCall<bool>("CONFIG SET", new(Verbs.ConfigSet, [name, value.Snapshot()]),
                static (ServerCommands _, in RespValue reply) => AclParser.Ok(in reply), RequiresAdmin: true), cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireServerResult<RespireResult>[]> ExecuteOnAllNodesAsync(RespireCommand command, ReadOnlySpan<RespireValue> arguments = default, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<RespireServerResult<RespireResult>[]>.Start();

        try
        {
            var words = ValidateNodeCommand(command, arguments, nameof(command), out var operation, out var firstArgumentIndex);
            var raw = CreateRawNodeCommand(command, words, operation, firstArgumentIndex, SnapshotNodeArguments(arguments, nameof(arguments)),
                client.Core.ClientCache is not null, out var scope);

            return owner.Attach(ExecuteCallOnAllNodesAsync(new ServerCall<RespireResult>(operation, default,
                static (ServerCommands server, in RespValue reply) => RespireResult.CreateOwned(in reply, server.Serializer), Raw: raw, RawScope: scope),
                cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    // Explicit node commands use short-lived connections, so connection state cannot outlive the call.
    // Returns the name's words, sent as tokens. The operation is only the normalized command name, so inline
    // arguments ("CONFIG SET requirepass secret") never reach hooks or telemetry, matching the client's raw ExecuteAsync.
    internal static string[] ValidateNodeCommand(RespireCommand command, ReadOnlySpan<RespireValue> arguments, string parameterName,
        out string operation, out int firstArgumentIndex)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
        {
            throw new ArgumentException("A command name is required.", parameterName);
        }

        var words = command.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (IsConnectionScopedNodeCommand(command, words, arguments))
        {
            throw new NotSupportedException(
                $"{command.Name} requires connection affinity and cannot run on a short-lived node connection.");
        }

        // Node calls always apply CommandTimeout, so a blocking wait would fail when it expires.
        operation = RespireClient.RawOperationName(words, out firstArgumentIndex);

        if (RespireCommand.IsBlocking(operation, RespireCommand.Classify(operation), words.AsSpan(firstArgumentIndex), arguments))
        {
            throw new NotSupportedException(
                $"{command.Name} can block and cannot run on a node connection, which applies CommandTimeout. Use the client's ExecuteAsync instead.");
        }

        return words;
    }

    // Builds a raw node command the way the client's raw ExecuteAsync does, so it carries a caller-declared
    // cache policy, and classifies it before I/O. Classification throws for commands that disrupt tracking.
    internal static DynamicCommand CreateRawNodeCommand(RespireCommand command, string[] words, string operation, int firstArgumentIndex,
        RespireValue[] arguments, bool cached, out ClientSideCacheCoordinator.MutationScope scope)
    {
        var tokens = new RespireValue[words.Length + arguments.Length];

        for (var index = 0; index < words.Length; index++)
        {
            tokens[index] = words[index];
        }

        arguments.CopyTo(tokens, words.Length);
        var raw = new DynamicCommand(tokens, -1, firstArgumentIndex,
            command.HasExplicitCacheMutation ? command.CacheMutation : RespireCacheMutation.Unknown,
            hasExplicitCacheMutation: command.HasExplicitCacheMutation,
            cacheMetadata: cached ? ClientCacheCommandMetadata.Get(operation) : default);
        scope = cached ? ClientSideCacheCoordinator.ClassifyMutation(operation, raw) : default;

        return raw;
    }

    // Caller-supplied names carry no behavior metadata and may hold inline arguments ("WATCH key"),
    // so classify the first word, then let a known multiplexed CLIENT or SCRIPT subcommand through.
    private static bool IsConnectionScopedNodeCommand(RespireCommand command, string[] words, ReadOnlySpan<RespireValue> arguments)
    {
        var root = words[0].ToUpperInvariant();

        if (command.Behavior != RespireCommandBehavior.ConnectionScoped
            && RespireCommand.Classify(root) != RespireCommandBehavior.ConnectionScoped)
        {
            return false;
        }

        RespireValue subcommand = words.Length > 1 ? words[1] : arguments.Length > 0 ? arguments[0] : default;

        return root switch
        {
            "CLIENT" => !RespireClient.IsMultiplexedClientSubcommand(subcommand),
            "SCRIPT" => !RespireClient.IsMultiplexedScriptSubcommand(subcommand),
            _ => true,
        };
    }

    internal static RespireValue[] SnapshotNodeArguments(ReadOnlySpan<RespireValue> arguments, string parameterName)
    {
        var tokens = new RespireValue[arguments.Length];

        for (var index = 0; index < arguments.Length; index++)
        {
            RespireValue.ThrowIfNull(arguments[index], parameterName);
            tokens[index] = arguments[index].Snapshot();
        }

        return tokens;
    }
}

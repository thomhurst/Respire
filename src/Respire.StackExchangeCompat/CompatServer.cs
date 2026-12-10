using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using StackExchange.Redis;

#pragma warning disable SER308

namespace Respire.StackExchangeCompat;

internal sealed partial class CompatServer(RespireConnectionMultiplexer owner, RespireEndpoint node, EndPoint endpoint) : IServer
{
    // The multiplexer owns the node's client and may close it when the node leaves the topology.
    // Resolving it per call lets a retained handle reconnect instead of failing.
    internal RespireClient Client => owner.GetServerClient(node);

    public IConnectionMultiplexer Multiplexer => owner;

    public EndPoint EndPoint => endpoint;

    public bool IsConnected
    {
        get
        {
            var client = Client;

            try
            {
                owner.Wait(owner.Run(async token =>
                {
                    await client.Core.EnsureConnectedAsync(token).ConfigureAwait(false);
                    return true;
                }));
            }
            catch (Exception error) when (error is RespireConnectionException or SocketException
                or AuthenticationException or IOException or RespireTimeoutException or TimeoutException)
            {
                return false;
            }

            return client.IsConnected;
        }
    }

    public bool IsReplica => owner.Wait(owner.Run(async token =>
        (await Client.Server.RoleAsync(token).ConfigureAwait(false)).Kind == RespireServerRoleKind.Replica));

    private static void ValidateFlags(CommandFlags flags)
    {
        if (flags != CommandFlags.None)
        {
            throw Compatibility.Unsupported($"IServer CommandFlags {flags}; use None for endpoint-targeted calls");
        }
    }

    public Task<string?> InfoRawAsync(RedisValue section = default, CommandFlags flags = CommandFlags.None)
    {
        ValidateFlags(flags);
        return owner.Run<string?>(async token => await Client.Server.InfoAsync(section.IsNull ? null : (string?)section, token).ConfigureAwait(false));
    }

    public string? InfoRaw(RedisValue section = default, CommandFlags flags = CommandFlags.None) => owner.Wait(InfoRawAsync(section, flags));

    public Task<DateTime> TimeAsync(CommandFlags flags = CommandFlags.None)
    {
        ValidateFlags(flags);
        return owner.Run(async token => (await Client.Server.TimeAsync(token).ConfigureAwait(false)).UtcDateTime);
    }

    public DateTime Time(CommandFlags flags = CommandFlags.None) => owner.Wait(TimeAsync(flags));

    public void Wait(Task task) => owner.Wait(task);

    public T Wait<T>(Task<T> task) => owner.Wait(task);

    public void WaitAll(params Task[] tasks) => owner.WaitAll(tasks);

    public bool TryWait(Task task)
    {
        try
        {
            Wait(task);
            return true;
        }
        catch (TimeoutException) { return false; }
    }
}

---
title: SignalR scale-out
description: Share a Respire client across SignalR servers, with Microsoft Redis backplane interoperability.
---

# SignalR scale-out

`Respire.SignalR` is a SignalR backplane (`HubLifetimeManager<THub>`) on Respire pub/sub. It
routes broadcasts, connection and user messages, groups, and client results across servers, and
interoperates with Microsoft's Redis backplane.

```bash
dotnet add package Respire.SignalR
dotnet add package Respire.DependencyInjection
```

## Register the backplane

```csharp
using Respire.DependencyInjection;
using Respire.SignalR;

builder.Services.AddRespire("redis://localhost");
builder.Services.AddSignalR().AddRespire(options =>
{
    options.ChannelPrefix = "myapp:";
    options.SubscriptionBufferSize = 1024;
    options.GroupAckTimeout = TimeSpan.FromSeconds(30);
});
```

Map hubs with the usual `MapHub<THub>`.

- Register the shared `RespireClient` before a hub lifetime manager is resolved.
- Subscriptions start on the first connection or send. If that fails, the operation fails and a
  later one retries.
- The container owns a client created by `services.AddRespire`; you own a client you supply. The
  backplane never disposes the client, so dispose the host before a client you own.
- In a hosted app, the backplane stops its subscriptions when the application stops, before the
  container disposes the client. A normal shutdown does not log `SubscriptionEnded`; that event
  means a subscription ended while the app was still running.

For client results, point every app at the same writable backplane endpoint, or use a
topology-aware client configured for the same deployment, such as one using Sentinel to discover
the writable primary. Outside Cluster, a direct connection to a read replica can receive an
invocation even when the primary reports zero subscribers. The calling app then reports that
the client is missing, and the replica cannot publish the result back to the primary.

| Option | Default | Meaning |
| --- | --- | --- |
| `ChannelPrefix` | `""` | Literal channel prefix; no separator is added |
| `SubscriptionBufferSize` | 1024 | Messages buffered per channel; overflow drops the oldest |
| `GroupAckTimeout` | 30 seconds | How long a remote group change waits for acknowledgement |
| `RemoteClientResultTimeout` | 30 seconds | How long a receiving server keeps forwarded client-result state (up to 4,294,967,294 ms) |
| `UseShardedPubSub` | `false` | Use sharded pub/sub (see [Cluster](#cluster-and-sharded-pubsub)) |

## Check group and user subscribers

`AddSignalR().AddRespire()` registers `IRespireHubSubscribers<THub>` for injection. Use
`GetGroupsWithSubscribersAsync` before sending to many mostly empty groups. Use
`GetConnectedUsersAsync` to find which of the supplied user IDs currently have a subscriber
on this hub. Both return matching names once, in input order, using the backplane's prefixes
and pub/sub mode.

```csharp
using Microsoft.AspNetCore.SignalR;
using Respire.SignalR;

async Task NotifyAsync<THub>(IRespireHubSubscribers<THub> subscribers, IHubContext<THub> hub,
    IReadOnlyList<string> groups, string message, CancellationToken cancellationToken)
    where THub : Hub
{
    IReadOnlyList<string> targets = groups;
    try
    {
        targets = await subscribers.GetGroupsWithSubscribersAsync(groups, cancellationToken);
    }
    catch (Exception) when (!cancellationToken.IsCancellationRequested)
    {
        // If Redis cannot check the audience, attempt delivery to every requested group.
    }

    await hub.Clients.Groups(targets).SendAsync("message", message, cancellationToken);
}
```

Subscriptions can change between the query and delivery. Send directly to every requested
group when a connection joining during that interval must receive the message. User results
are a presence hint. They do not establish identity or authorize access.

Standalone sends one batched `PUBSUB NUMSUB` or `PUBSUB SHARDNUMSUB`. Counts are local to
that node. Point every server's queries and subscriptions at the same writable endpoint.
If some servers subscribe on a read replica, the primary can report zero for active groups
or users. Send to the full audience when servers use different endpoints.

In classic Cluster mode, the query uses `CLUSTER NODES` and checks every discovered node,
including replicas. In sharded mode, it batches channels by slot primary. The query throws
if a required node fails or the client detects an ownership change during a sharded query.
During slot migration, a subscription can reach the new primary while the client still queries
the old one. A zero count then omits that group or user without triggering the example's fallback.
Send to the full audience when delivery must include subscribers that have moved.

Request and reply sizes grow with the number of distinct names in each batch. If you need
to bound the size of a Redis command, query smaller batches. Each batch adds a round trip
to each node it queries.

## React when a user comes online or goes offline

`AddSignalR().AddRespire()` also registers `IRespireHubPresence<THub>`. Its
`UserPresenceChanged` event reports when a user's first connection to the hub opens on any
server, and when their last connection closes on every server. Use it to tell a user's
contacts that they are online or offline, without tracking connection IDs yourself.

<!-- doc-test-tail-declaration: split-before=sealed class ChatHub -->
```csharp
using Microsoft.AspNetCore.SignalR;
using Respire.SignalR;

var app = builder.Build();

// Attach the handler before the app starts accepting connections.
var presence = app.Services.GetRequiredService<IRespireHubPresence<ChatHub>>();
presence.UserPresenceChanged += async (transition, cancellationToken) =>
{
    // Handlers can finish out of order, so pass the version on. Subscribers apply an update
    // only when its version is greater than the last one they applied for that user.
    await PublishPresenceAsync(transition.UserId, transition.Connected, transition.Version,
        cancellationToken);
};

sealed class ChatHub : Hub;

// Sends the update to the user's contacts, for example through IHubContext<ChatHub>.
static Task PublishPresenceAsync(string userId, bool online, long version,
    CancellationToken cancellationToken) => Task.CompletedTask;
```

### How transitions are decided

Each server counts how many of a user's connections it holds. When a handler is attached,
a server records in Redis that it holds the user when their first connection on that server
opens, and removes that record when their last connection on that server closes. A single
atomic script makes each change and checks whether another server still holds the user. The
change that leaves no other server holding the user reports the transition, on the server
that made it. Because the check and the change cannot be interleaved, two servers that
change the same user at the same time cannot both miss a transition, including when one
server's last connection closes while another server's first connection opens.

Each server keeps a lease in Redis and renews it every 10 seconds. A server whose lease has
expired stops counting, so a crashed server cannot keep its users online. If a server finds
that its own lease expired, it records all of its users again at once.

### Order transitions with their version

The same script also gives each change a `Version` that increases with every presence change
for the user, on any server. Handlers can finish out of order: a disconnection handler on one
server can publish after the handler for a newer connection on another server, and on one
server a user who reconnects quickly can be reported as connected while the handler for
their previous disconnection is still running. Keep the version with each user's published
presence, and ignore a transition whose version is not greater than the stored one. The
latest version then always reflects the user's latest change. Versions are at least the
Redis server's clock in milliseconds, so they keep increasing after a user's presence record
expires, unless that clock moves back.

### Limits

- Attach a handler on every server, before the hub accepts connections. Servers without a
  handler, including Microsoft's backplane, are not recorded, so their users do not count.
- The backplane awaits each handler before it finishes opening or closing the connection, so
  keep handlers short. It logs and ignores handler exceptions. The token is canceled when the
  backplane stops.
- A server that stops without closing its connections, for example after a crash, reports
  nothing for its users. Its records stop counting when its lease expires, within 30
  seconds; the next connection for one of those users on another server is then reported as
  connected. A server that shuts down cleanly removes itself from its users' records and
  releases its lease at once, but also reports nothing for the connections it was holding.
  Have clients re-read presence after they reconnect.
- A transition can be reported twice: when a Redis call fails, the server retries on its
  next lease renewal, and after a lapsed lease it records its users again. A failed call
  logs warning event 22, and the connection still succeeds. A connection that opens while
  Redis cannot be reached is reported once the retry succeeds.
- If Redis loses acknowledged writes, for example in a failover to a replica that had not
  received them, a transition can be missed.

Apps that attach no handler pay nothing: connections make no presence requests. With a
handler, a user's first and last connection on each server each run one script, and each
server renews its lease every 10 seconds. Every 10 minutes, each server also extends the
Redis record of every user it holds, 256 commands at a time. The server runs the script while
it holds the lock that orders user subscription changes. That lock is shared by all users on
the server, so a burst of users connecting or leaving at once takes one extra round trip per
user.

In Redis, presence uses one hash per user, holding the IDs of the servers that hold the user
and the user's version, and one lease key per server. A user's hash expires one hour after
the last change or refresh, so records of users that no server holds are removed. All of a
hub's presence keys share one Cluster hash tag built from the client's pub/sub prefix,
`ChannelPrefix` and the hub's type name, the same parts that name the hub's channels, so
apps that share channels share presence and other apps do not. In Cluster mode the keys are
stored in one slot. A client key prefix applies to these keys.

## Migrate from Microsoft's Redis backplane

Regular pub/sub is the default and interoperates with
`Microsoft.AspNetCore.SignalR.StackExchangeRedis` (.NET 10 and .NET 11, in both directions,
including client results). JSON and MessagePack hub protocols work as usual; MessagePack needs
`AddMessagePackProtocol` on every server.

During a rolling migration, keep these identical on every server:

- The hub's fully qualified type name
- The supported hub protocols
- The Redis deployment
- The physical channel prefix

Microsoft's `Configuration.ChannelPrefix = RedisChannel.Literal("myapp:")` matches
`ChannelPrefix = "myapp:"` when the client's `PubSubPrefix` is empty. A `PubSubPrefix` comes
before the adapter prefix, so include it in Microsoft's prefix. Key prefixes and database numbers
do not isolate channels.

If a future Microsoft release changes its message format, verify compatibility before upgrading a
mixed deployment. Follow Microsoft's
[Redis backplane guidance](https://learn.microsoft.com/en-us/aspnet/core/signalr/redis-backplane?view=aspnetcore-10.0)
and configure session affinity where your transports need it
([scale-out guidance](https://learn.microsoft.com/en-us/aspnet/core/signalr/scale?view=aspnetcore-10.0)).

## Cluster and sharded pub/sub

Configure the shared client for Cluster, then opt into sharded pub/sub:

```csharp
using Respire.DependencyInjection;
using Respire.SignalR;

builder.Services.AddRespire(_ => RespireOptions.Parse("redis://localhost:7000")
    with { UseCluster = true });
builder.Services.AddSignalR().AddRespire(options =>
{
    options.ChannelPrefix = "myapp:";
    options.UseShardedPubSub = true;
});
```

Sharded pub/sub uses `SSUBSCRIBE`/`SPUBLISH` (Redis 7+). Every server must enable it; Microsoft's
backplane and regular Respire subscriptions cannot join a sharded deployment. Regular Cluster
pub/sub stays available for migration.

## Delivery gaps and pending operations

Redis pub/sub has no replay. Messages published while disconnected, or dropped from a full
buffer, are lost; Respire resubscribes but does not recreate them. For durable delivery, store
state separately and let clients reload it after reconnecting.

Each gap is logged as a warning with the channel, reason (`Reconnect`, `BufferOverflow`, or both),
and the local drop count (unknown for reconnects). A subscription that cannot recover is logged as
ended. The `Respire.SignalR` meter (register with `AddMeter`) exposes:

| Instrument | Meaning |
| --- | --- |
| `respire.signalr.delivery.gaps` | Observed gaps |
| `respire.signalr.messages.dropped` | Known local buffer discards |

Both have `signalr.hub` and `reason` tags, and no channel, group, user, or connection IDs.

Pending operations:

- Remote group changes wait up to `GroupAckTimeout` and honor cancellation. After a timeout or
  gap, the outcome can be unknown.
- Always pass client-result invocations a cancellation token with a deadline. A remote server can
  disappear, a completion can be lost, and Microsoft's provider sends no cancellation.
- Respire peers exchange a heartbeat each second while a remote client result is pending. Once
  the caller receives the first heartbeat, five seconds without one faults the invocation with
  `HubException` on the next heartbeat check. This detects an owning server crash or an extended
  backplane outage without waiting for the client-result deadline. A slow client handler on a
  healthy server continues to receive heartbeats. Microsoft and older Respire peers do not send
  heartbeats, so calls to them still need a caller deadline; the same applies if the owner fails
  before its first heartbeat arrives. The extension uses a separate channel and works with
  regular and sharded pub/sub.
- The receiving server drops forwarded client-result state after `RemoteClientResultTimeout` and
  sends an error completion if it can. This does not stop the client handler. Debug event
  `RemoteResultExpired` (18) logs the invocation ID and `timeout` or `disconnect`.
- Cancelling on a Respire origin cancels the invocation task, even after publishing. Late
  completions are ignored.
- On Cluster, [regular `PUBLISH`](https://redis.io/docs/latest/commands/publish/) counts only
  node-local receivers, so zero receivers does not prove a client is missing. Standalone and
  sharded sends detect a missing subscriber immediately.
- Disposing the manager settles pending local waits.

## License and implementation reference

The channel conventions and lifecycle helpers are adapted from the MIT-licensed
[ASP.NET Core Redis backplane at v8.0.31](https://github.com/dotnet/aspnetcore/tree/v8.0.31/src/SignalR/server/StackExchangeRedis).
Respire's backplane interoperates with `Microsoft.AspNetCore.SignalR.StackExchangeRedis`
(10.0.15 on .NET 10 and 11.0.0 on .NET 11).
The package includes Microsoft's copyright and license notice in
`licenses/LICENSE-Microsoft.txt`.

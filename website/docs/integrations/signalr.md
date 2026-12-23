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
| `SubscriptionBufferSize` | 1024 | Messages buffered per channel; overflow drops the oldest. Group changes between servers buffer at least 65,536 |
| `MaxPendingMessagesPerConnection` | 1024 | Broadcast, group and user messages that can wait for one slow client (see [Slow clients](#slow-clients)) |
| `AbortSlowConnections` | `true` | Close a connection that exceeds that limit, instead of making its channels wait |
| `GroupAckTimeout` | 30 seconds | How long a remote group change waits for acknowledgement |
| `RemoteClientResultTimeout` | 30 seconds | How long a receiving server keeps forwarded client-result state (up to 4,294,967,294 ms) |
| `UseShardedPubSub` | `false` | Use sharded pub/sub (see [Cluster](#cluster-and-sharded-pubsub)) |

## Slow clients

A client that stops reading, such as a phone that loses signal, does not delay broadcast, group or
user messages to other clients. Its messages wait on the server, in order for each channel, and are
sent if it starts reading again.

When `MaxPendingMessagesPerConnection` messages are already waiting and another arrives, the server
discards them and closes the connection. SignalR tells the client that it may reconnect, so a client
with automatic reconnect enabled opens a new connection. Messages it missed are not replayed, so
reload state and rejoin groups after reconnecting.

A client that is still not reading cannot receive the close message. It is sent no more broadcast,
group or user messages, and its connection ends when SignalR's own timeouts expire.

The limit counts messages, not bytes. Raise it if you send bursts that healthy clients need time to
receive, and lower it to use less memory for stalled clients. Clients on the same server share the
memory of a message sent to all of them.

Each closed connection logs warning `SlowConnectionAborted` (26) and adds to the
`respire.signalr.connections.aborted` counter.

Set `AbortSlowConnections` to `false` to keep the connection open. Once its limit is reached, each
channel that has a message for the client waits until there is room. Other recipients on that server
wait too, and when the channel's `SubscriptionBufferSize` overflows, the oldest messages are lost for
all of them.

Messages sent to one connection ID from another server do not count towards the limit. They wait in
that connection's own channel buffer, which drops the oldest when it overflows.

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

To test code that uses these queries without a Redis container, point every host's client at one
[`RespireFakeServer`](../guides/in-memory-testing.md). It answers `PUBSUB NUMSUB` and `PUBSUB SHARDNUMSUB`
from its own subscriptions, so counts never include other tests' traffic. A fault rule can fail the query
without an ACL change.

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
latest version then always reflects the user's latest change. A version is the Redis
server's clock in microseconds, or one more than the user's previous version when that is
greater. A version leads the clock only when the user changes more than once in one
microsecond, and then by one microsecond per extra change. A record expires only after an
hour without changes, by which time the clock has passed every earlier version. Versions
therefore keep increasing after a user's presence record expires, unless the Redis clock
moves back. Deleting a record by hand can break this order for a version that still leads
the clock, so let records expire instead.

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
- A transition can be reported twice: when a Redis call fails, the server retries within 10
  seconds, and after a lapsed lease it records its users again. A failed call logs warning
  event 22, and the connection still succeeds. A connection that opens while Redis cannot be
  reached is reported once the retry succeeds. The retry reports it even if Redis applied the
  first attempt and only its reply was lost, and even if another server has since connected
  the user, so it may repeat that server's report. If the connection has closed by the time
  of the retry, the retry reports the user connected when another server still holds them,
  and disconnected otherwise.
- If Redis loses acknowledged writes, for example in a failover to a replica that had not
  received them, a transition can be missed.

Apps that attach no handler pay nothing: connections make no presence requests. With a
handler, a user's first and last connection on each server each run one script, and each
server renews its lease every 10 seconds. Every 10 minutes, each server also extends the
Redis record of every user it holds, 256 commands at a time. Lease renewal runs on its own
timer, so retries and these refreshes never delay it. Each user's changes run in order, and
different users do not wait for each other. After a server's lease lapses, it records its users
again, up to 64 at a time, so handlers for different users can run at the same time.

In Redis, presence uses one hash per user, holding the IDs of the servers that hold the user
and the user's version, and one lease key per server. A user's hash expires one hour after
the last change or refresh, so records of users that no server holds are removed. All of a
hub's presence keys share one Cluster hash tag: the hex encoding of the hub's physical
channel prefix, which is the client's pub/sub prefix bytes followed by `ChannelPrefix` and the
hub's type name in UTF-8. Apps that share channels share presence, however their prefixes
are configured, and other apps do not. In Cluster mode the keys are stored in one slot. A
client key prefix applies to these keys.

## Manage groups by user

A common way to reach a large audience is one group per resource, such as a document or a room:
each authorized connection joins when it opens the resource, and each change is sent once to the
group. Revoking access then means removing a user's connections from the group, wherever they are
connected. `AddSignalR().AddRespire()` registers `IRespireHubUserGroups<THub>` for that, and
`IRespireHubUserGroupMoves<THub>` for moving a user between groups, so you do not need to track
connection IDs yourself. It also registers `IRespireHubConnectionGroups<THub>`, which takes one
connection [out of several groups together](#leave-several-groups-together).

```csharp
using Microsoft.AspNetCore.SignalR;
using Respire.SignalR;

async Task RevokeAsync<THub>(IRespireHubUserGroups<THub> userGroups, IHubContext<THub> hub,
    string userId, string group, CancellationToken cancellationToken)
    where THub : Hub
{
    await userGroups.RemoveUserFromGroupAsync(userId, group, cancellationToken);
    // The user's connections have left the group on every server before this send.
    await hub.Clients.Group(group).SendAsync("memberRemoved", userId, cancellationToken);
}

async Task DemoteAsync<THub>(IRespireHubUserGroupMoves<THub> userGroupMoves, string userId, string document,
    CancellationToken cancellationToken)
    where THub : Hub
{
    // Only connections that have this document open are in its editors group, so only they move.
    await userGroupMoves.MoveUserBetweenGroupsAsync(userId, $"{document}:editors", $"{document}:readers",
        cancellationToken);
}

Task CommentAsync<THub>(IRespireHubUserGroups<THub> userGroups, string group, string comment,
    IReadOnlyList<string> usersWhoBlockedAuthor, CancellationToken cancellationToken)
    where THub : Hub
    => userGroups.SendGroupExceptUsersAsync(group, "comment", [comment], usersWhoBlockedAuthor, cancellationToken);
```

| Method | Effect |
| --- | --- |
| `AddUserToGroupAsync` | Adds each of the user's current connections, on every server, to the group |
| `RemoveUserFromGroupAsync` | Removes each of the user's current connections, on every server, from the group |
| `MoveUserBetweenGroupsAsync` | Moves the user's connections that are in the source group, on every server, to the destination group |
| `SendGroupExceptUsersAsync` | Sends to the group, skipping every connection of the listed users |

User IDs are the values from SignalR's `IUserIdProvider`, compared ordinally.

The membership changes (add, remove and move) complete when every server has applied the
change to its own connections, including servers where the user has none. A send to the group
after the call returns reaches the added connections and skips the removed ones. If a server does
not acknowledge within `GroupAckTimeout`, the call throws `TimeoutException`. The change can then
be applied on some servers only, so retry it or treat the outcome as unknown. A server that starts
or stops during the call can also cause a timeout.

These calls change only connections that exist when each server processes them. A connection the
user opens afterwards does not inherit the change, so keep the access check in your hub's join
path, where each new connection joins the group.

Use `IRespireHubUserGroupMoves<THub>.MoveUserBetweenGroupsAsync` when a user's role changes within a
resource. Removing the user from one group and adding them to the other would also add connections
that never opened the resource. A move changes only connections in the source group:

- Each connection joins the destination before it leaves the source. A send during the move can reach
  it through both groups, and a failed join leaves it in the source group, where a repeated call finds it.
- Repeating a completed move does nothing.
- A connection's move never interleaves with its other membership changes. When a connection closes the
  resource, [leave all of its groups together](#leave-several-groups-together).

`SendGroupExceptUsersAsync` sends one message; each server skips its own connections of the
excluded users. With an empty exclusion list it is an ordinary group send.

Each server applies one user's membership changes in the order it receives them. It applies
changes for different users at the same time, up to 512 at once, and buffers up to 65,536 more, or
`SubscriptionBufferSize` if that is larger. A change dropped by an overflow times out.

Each operation takes one broadcast to every server of the hub, and each server acknowledges a
membership change. The caller waits for as many acknowledgements as the broadcast reached, which
needs an exact receiver count. Standalone and sharded pub/sub report one. Regular Cluster
pub/sub counts only node-local receivers, so on Cluster, the membership
changes need `UseShardedPubSub` and otherwise throw `NotSupportedException`.
`SendGroupExceptUsersAsync` works in every mode.

Outside Cluster, every server must subscribe on the writable primary for these membership changes,
as for client results. A primary's receiver count leaves out subscribers on its read replicas,
although they receive the broadcast, and a replica cannot publish back to the primary. With a
server connected directly to a replica, a call from another server can complete before that server
applies the change, and a call from that server never reaches the others. Point every server at
the same writable endpoint, or use a topology-aware client such as one using Sentinel.

Redis also counts one receiver for each client connection, so each hub lifetime manager needs its
own `RespireClient` for these membership changes. When several hosts in one process share a client,
or views of it such as `WithKeyPrefix`, their managers for the same hub share one subscription. They
then do not acknowledge membership changes and log warning `SharedUserGroupSubscription` (25), so
callers on other servers time out. A call from one of them throws `NotSupportedException`.

Every server must run a Respire backplane that supports these operations:

- Microsoft's backplane and older Respire servers ignore membership changes by user, and the caller
  does not wait for them, so their connections keep their memberships.
- Respire servers that support adding and removing users but not moves reject a move without
  acknowledging it, so `MoveUserBetweenGroupsAsync` throws `TimeoutException`. Upgrade every server
  before you use it.
- They cannot apply a user exclusion, so they drop a `SendGroupExceptUsersAsync` message with a
  non-empty exclusion list, and log an error, rather than deliver it to excluded users. Their
  other group members miss that message.

### Find whom a permission change affects

Some permission changes do not name the users who lost access, or the resources they lost. Use
`IRespireHubUserGroups<THub>` to find out who is connected, then check only those against your
permissions:

```csharp
using Microsoft.AspNetCore.SignalR;
using Respire.SignalR;

// The document changed from "everyone in the organization" to "invited people only".
async Task DocumentRestrictedAsync<THub>(IRespireHubUserGroups<THub> userGroups, string document,
    Func<IReadOnlyList<string>, Task<IReadOnlyList<string>>> findUsersWithoutAccess,
    CancellationToken cancellationToken)
    where THub : Hub
{
    // Save the new permissions first, so that a connection joining now is checked against them.
    IReadOnlyList<string> users = await userGroups.GetUsersInGroupsAsync(
        [$"{document}:editors", $"{document}:readers"], cancellationToken);

    foreach (string userId in await findUsersWithoutAccess(users))
    {
        await userGroups.RemoveUserFromGroupAsync(userId, $"{document}:editors", cancellationToken);
        await userGroups.RemoveUserFromGroupAsync(userId, $"{document}:readers", cancellationToken);
    }
}

// The user lost access to many documents, of which they have one or two open.
async Task UserRestrictedAsync<THub>(IRespireHubUserGroups<THub> userGroups, string userId,
    Func<IReadOnlyList<string>, Task<IReadOnlyList<string>>> findGroupsWithoutAccess,
    CancellationToken cancellationToken)
    where THub : Hub
{
    IReadOnlyList<string> groups = await userGroups.GetGroupsOfUserAsync(userId, cancellationToken);

    foreach (string group in await findGroupsWithoutAccess(groups))
    {
        await userGroups.RemoveUserFromGroupAsync(userId, group, cancellationToken);
    }
}
```

| Method | Result |
| --- | --- |
| `GetUsersInGroupsAsync` | Each user with a connection in any of the groups, on any server |
| `GetGroupsOfUserAsync` | Each group that any of the user's connections is in, on any server |

Each name appears once, in no particular order. Connections without a user identifier are left out.

- A user who leaves the groups while the call runs can still be listed.
- If you wrap `IRespireHubUserGroups<THub>` in your own class, forward both methods to the wrapped service. A class
  that does not implement them throws `NotSupportedException`.
- The first example removes the user from two groups with separate calls. A move from `readers` to `editors`
  between them would leave the user in `editors`. If your app moves users between these groups, check the
  saved permissions before each move, and do not let a move start on an earlier check once you revoke access.
- A connection that joins a group after its server answers is not listed. Save the permission change
  before you call these methods, and check access in your hub's join path.
- If a server does not answer within `GroupAckTimeout`, the call throws `TimeoutException` instead of
  returning a partial list. You can repeat it.
- The requirements of the membership changes above also apply: `UseShardedPubSub` on Cluster, the
  writable primary outside Cluster, and one `RespireClient` for each hub lifetime manager.
- Respire servers that do not support these methods make the call time out, so upgrade every server
  first. Servers that run Microsoft's backplane are not asked, so their connections are not listed.
- A server that is reconnecting to Redis when you call is not asked either, so its connections can be missing.

Each call sends one request to every server, however many groups you pass, and each server answers
with one message that grows with the number of names it found. Outside Cluster, the call first asks
Redis whether any of the groups, or the user, has a subscriber, and sends no request to other servers
when none has. On Cluster it always asks every server, because a subscriber count can be wrong while a slot migrates.

### Leave several groups together

When a connection closes a resource that has several groups, remove it from all of them with one
`RemoveFromGroupsAsync` call. With separate `RemoveFromGroupAsync` calls, a move that lands between
them can put the connection back in a group it already left.

<!-- doc-test-declaration -->
```csharp
using Microsoft.AspNetCore.SignalR;
using Respire.SignalR;

public sealed class DocumentHub(IRespireHubConnectionGroups<DocumentHub> connectionGroups) : Hub
{
    public Task CloseDocument(string document)
        => connectionGroups.RemoveFromGroupsAsync(Context.ConnectionId,
            [$"{document}:editors", $"{document}:readers"], Context.ConnectionAborted);
}
```

A move between two of the listed groups, in either direction, runs wholly before or after the call,
so the connection ends in neither group. A message sent to one of the groups during the call can still
arrive. Groups that the connection is not in are ignored.

If a Redis unsubscribe fails, the connection still leaves every listed group and the call reports the
failure. The connection can be on any server, and this call works in every pub/sub mode. A call for a
connection on another server throws `TimeoutException` if that server does not acknowledge within
`GroupAckTimeout`, for example because the connection has closed. Servers that run Microsoft's
backplane or an older Respire version do not support this operation: they leave the groups unchanged
and the call times out. Upgrade every server before you use it for remote connections.

## Migrate from Microsoft's Redis backplane

Regular pub/sub is the default and interoperates with
`Microsoft.AspNetCore.SignalR.StackExchangeRedis` (.NET 10 and .NET 11, in both directions,
including client results). JSON and MessagePack hub protocols work as usual; MessagePack needs
`AddMessagePackProtocol` on every server.

`Respire.SignalR` does not depend on a MessagePack package, so you can use either package that
provides `AddMessagePackProtocol`:

- `Microsoft.AspNetCore.SignalR.Protocols.MessagePack`. It does not support MessagePack 4. If your
  app or another dependency, such as `Respire.Serialization.MessagePack`, brings in MessagePack 4,
  setting up the protocol throws `MissingMethodException` at runtime.
- `MessagePack.SignalR`, for MessagePack 4. Import the `MessagePack.SignalR` namespace to call
  `AddMessagePackProtocol()`.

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
| `respire.signalr.connections.aborted` | Connections closed because their [client was too slow](#slow-clients) |

All have a `signalr.hub` tag, and the first two also have `reason`. None has channel, group, user, or
connection IDs.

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

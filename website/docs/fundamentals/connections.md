---
title: Connections and options
description: Configure endpoints, timeouts, reconnects, and connection lifecycle.
---

# Connections and options

Connect with a URI for the common case, or with `RespireOptions` for explicit control. This page covers connection strings, timeouts, protocol, Cluster, Sentinel, and replica reads.

Related guides: [circuit breakers](../guides/circuit-breakers.md) stop sending commands to an unhealthy endpoint, [connection recovery](../guides/reconnect-policy.md) controls reconnect backoff, and [node address mapping](../guides/node-address-mapping.md) handles deployments that advertise internal node addresses.

## Connect immediately

```csharp
await using var redis = await RespireClient.ConnectAsync("redis://localhost:6379/0");
```

`ConnectAsync` connects before returning, so an unreachable server fails here. Standalone clients throw the underlying error, such as `SocketException` (refused) or `RespireTimeoutException` (`ConnectTimeout` expired). Cluster clients wrap seed failures in `RespireConnectionException`.

On a standalone connection, a rejected password or a server that requires one (`WRONGPASS`, `NOAUTH`, or any `AUTH` error) throws `RespireAuthenticationException`, a `RespireConnectionException`, whether the password comes from `Password`, the connection string, or a credential provider. With a plain password, `InnerException` is the `RespireServerException` with the server's reply. With a credential provider, the message omits the server reply because it can echo the secret. Command retries skip authentication failures, and authentication failures do not count toward an endpoint's circuit breaker.

Cluster clients try the remaining seeds after an authentication failure, and connecting with several connection candidates tries the remaining candidates. When every attempt fails, both throw `RespireConnectionException`, and the `RespireAuthenticationException` appears in its inner exception tree. To detect rejected credentials there, catch `RespireConnectionException` and walk `InnerException` (an `AggregateException` when several attempts fail).

When all Cluster seeds fail, the exception message lists the configured seed endpoints, and `InnerException` preserves the candidate failures (an `AggregateException` when several fail). Check those addresses from the application's network, then check TLS settings and credentials against the inner errors. IPv6 addresses are bracketed so the port is unambiguous. Caller cancellation still throws `OperationCanceledException` rather than a seed-exhaustion error.

## Lazy creation

Use `Create` when the application must start before Redis:

```csharp
await using var redis = RespireClient.Create(options);
```

`Create` performs no network I/O. The first command connects; a later command retries a failed attempt. Dependency-injection registration uses `Create`, so Redis availability does not block host startup. A hosted client then connects in the background; see [connect at startup](../integrations/dependency-injection.md#connect-at-startup).

## Command continuations

`ContinuationDispatch` controls where the code after a command `await` runs when its reply
arrives. Replies complete in wire order. Each connection delivers them from one runner.

- `Adaptive` (default): continuations run inline on the delivery runner while they are fast,
  so tight loops avoid a thread-pool hop per reply. When continuations keep doing enough CPU
  work to delay the replies queued behind them, Respire queues them to the thread pool for a
  short window, then checks again. A reply with nothing queued behind it always runs inline.
- `Inline`: continuations always run on the delivery runner. Callers that do CPU work after an
  `await` then take turns on that one thread, and a slow continuation delays every other caller
  on the connection.
- `ThreadPool`: every pending command's continuation is queued to the thread pool. This gives
  the strongest isolation, but each reply pays for a work item even when continuations are
  trivial.

```csharp
var options = new RespireOptions
{
    Endpoints = [new("localhost", 6379)],
    ContinuationDispatch = RespireContinuationDispatch.ThreadPool,
};
```

Continuations dispatched to the thread pool can run concurrently and in any order. An await
whose result is already available still completes synchronously. Thread-pool starvation can
delay queued continuations.

`Adaptive` suits most applications: it keeps inline throughput for trivial continuations
(where `ThreadPool` is noticeably slower) and matches `ThreadPool` once continuations do a few
microseconds of CPU work per reply (where `Inline` becomes several times slower).

Inline continuations can still block, for example with a synchronous wait. `StalledDeliveryThreshold`
controls how long waiting replies can sit behind a continuation that is not making progress
before another thread takes over delivery. It defaults to 20 ms and accepts values of at
least 1 ms. Timer resolution can lengthen short thresholds, to about 15 ms on Windows. This
is a fallback, not a latency guarantee, particularly under thread-pool starvation. The warning
`ConnectionContinuationDeliveryBlocked` is logged each time it happens.

Both options are available on the DI builder and through configuration.

## Custom connection streams

Set `RespireOptions.ConnectionFactory` to supply a connected duplex `Stream`. Use this for custom sockets, tunnels, or an in-memory test transport:

```csharp
using System.Net.Sockets;

var options = new RespireOptions
{
    Endpoints = [new("cache.internal", 6379)],
    ConnectionFactory = async (endpoint, cancellationToken) =>
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            // Configure your socket or establish a tunnel to endpoint here.
            await socket.ConnectAsync(endpoint.Host, endpoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    },
};

await using var redis = await RespireClient.ConnectAsync(options);
```

The factory receives the Redis destination, including discovered nodes. It runs for every new physical connection: initial connections, reconnects, Cluster nodes, replicas, Sentinel discovery and monitoring, pub/sub, and dedicated blocking connections. Calls can overlap. Return a fresh stream each time; do not share a stream or send your own traffic after returning it. A Unix endpoint has its socket path in `Host` and a zero `Port`.

Return a readable and writable stream that supports concurrent asynchronous reads and writes. Respire takes ownership on return and disposes it on cancellation, setup failure, and connection closure. Disposal must unblock pending I/O. If acquisition throws, the factory must dispose any resources it created. `Respire.Testing` uses this same public hook.

Writes must reach the peer without a flush. Respire sends each outgoing batch with `WriteAsync` and does not call `Flush` or `FlushAsync` on the stream. Do not return a buffering wrapper that holds bytes until it is flushed; use a write-through transport stream.

The supplied token combines caller cancellation with `ConnectTimeout`. Observe it promptly throughout DNS, connect, and tunnel negotiation. Respire cannot interrupt a factory that ignores cancellation; if it returns after cancellation, Respire disposes the late stream. The connect deadline covers factory acquisition and TLS. Redis authentication and setup then use their normal command/handshake budgets.

Address mapping runs before the factory, so the factory receives the mapped destination. With `UseTls = true`, return the transport stream before Redis TLS. Respire applies `TlsOptions` after the factory returns. TLS uses the logical hostname unless `UseMappedHostForTls` selects the mapped hostname; an explicit `TlsOptions.TargetHost` takes precedence. Sentinel connections use their effective `SentinelUseTls` and `SentinelTlsOptions` overrides. A proxy or tunnel must finish negotiating before returning; configure any TLS to the proxy inside the factory.

The factory owns DNS, socket options, and proxy negotiation. Respire's built-in TCP keepalive and socket-buffer settings do not configure custom streams. Connection diagnostics identify the Redis destination; a custom stream does not expose the underlying network peer address. With `ConnectionFactory = null` (the default), Respire uses its ordinary socket transport. [Connection lifecycle hooks](../guides/connection-hooks.md) still surround the entire attempt.

For built-in proxy negotiation, use `RespireProxy.Socks5` or `RespireProxy.HttpConnect`.
See [SOCKS5 and HTTP proxies](../guides/proxies.md) for authentication, proxy-side DNS, and TLS examples.

## Multipath TCP on Linux

Set `RespireOptions.EnableMultipathTcp = true` to request Linux Multipath TCP (MPTCP)
for built-in TCP connections. It defaults to `false` and is also available on the
dependency injection builder and through configuration.

```csharp
await using var client = await RespireClient.ConnectAsync(new RespireOptions
{
    Endpoints = [new("redis.example.com", 6379)],
    EnableMultipathTcp = true,
});
```

Requirements and behavior:

- The client kernel must support MPTCP: Linux 5.6 or later, built with `CONFIG_MPTCP`
  and enabled with `net.mptcp.enabled=1`.
- Multiple paths also need an MPTCP-enabled server listener or terminating proxy, plus
  path-manager configuration such as `ip mptcp endpoint`. The client option alone does not
  make an ordinary Redis TCP listener use multiple paths. See the
  [Linux MPTCP documentation](https://www.kernel.org/doc/html/v6.12/networking/mptcp.html).
- Socket buffers, `TCP_NODELAY`, keepalive, TLS and connection timeouts still apply. The
  option is used for reconnects and for discovered Cluster nodes, replicas, Sentinel,
  pub/sub and dedicated connections.
- With the option enabled, DNS addresses are tried one at a time and share one
  `ConnectTimeout`, so an unreachable first address can use up the budget before later
  addresses are tried. Set `SplitConnectTimeoutAcrossAddresses` to avoid this; see
  [Host names with several addresses](#host-names-with-several-addresses).
- If MPTCP sockets are unavailable (libc cannot be loaded, or socket creation returns
  `EINVAL`, `EPROTONOSUPPORT` or `ENOPROTOOPT`), or the platform is not Linux, Respire uses
  ordinary TCP and logs the Information event `MultipathTcpFallback` (143). Other socket
  errors still fail the connection.
- If the server or a middlebox does not negotiate MPTCP, Linux continues over a single TCP
  path without a Respire event.
- A `ConnectionFactory` (including proxy helpers) owns the transport and must configure
  MPTCP itself. Unix sockets ignore the option.

## Host names with several addresses

When a host name resolves to several addresses, Respire tries them in the order DNS returns
them, and all attempts share one `ConnectTimeout`. If the first address is unreachable and
silently drops packets, that attempt can use the whole timeout before a healthy address is
tried. Two options change this. Both default to `false`.

```csharp
await using var client = await RespireClient.ConnectAsync(new RespireOptions
{
    Endpoints = [new("redis.example.com", 6379)],
    ConnectTimeout = TimeSpan.FromSeconds(6),
    SplitConnectTimeoutAcrossAddresses = true,
    ShuffleResolvedAddresses = true,
});
```

- `SplitConnectTimeoutAcrossAddresses` gives each address an equal share of the time left.
  With three addresses and a 6 second timeout, the first address gets 2 seconds. If it fails
  quickly, the remaining two addresses share the time that is left. The last address always gets
  all of the remaining time, so a connect that runs out of time still throws the usual
  `RespireTimeoutException`. If every address fails, the last address's error is thrown. DNS
  resolution counts against the timeout, and TLS uses whatever time remains after the TCP connect.
- `ShuffleResolvedAddresses` tries the addresses in random order, so new connections spread
  across the DNS records of one host name instead of always starting with the first record.
  Each connection shuffles separately.

Both options apply to built-in TCP connections, including Multipath TCP, for every connection
Respire opens: reconnects, discovered Cluster nodes, replicas, Sentinel, pub/sub and dedicated
connections. A `ConnectionFactory` owns DNS and ignores them, as do Unix sockets. They are also
available on the dependency injection builder and through configuration.

## Full configuration

```csharp
var options = new RespireOptions
{
    Endpoints = { new RespireEndpoint("cache.internal", 6379) },
    Username = configuration["Redis:Username"],
    Password = configuration["Redis:Password"],
    Database = 0,
    ClientName = "checkout-api",
    ConnectTimeout = TimeSpan.FromSeconds(5),
    CommandTimeout = TimeSpan.FromSeconds(2),
    Connections = 4,
    AllowAdmin = false,
    LoggerFactory = loggerFactory,
};

await using var redis = await RespireClient.ConnectAsync(options);
```

| Option | Default | Meaning |
| --- | --- | --- |
| `ConnectTimeout` | 10 s | Bounds each TCP/TLS connection attempt. Must be positive, with a timer limit of 4,294,967,294 whole milliseconds (about 49.7 days). |
| `CommandTimeout` | 10 s | Reply budget; `null` disables it. Blocking commands use their own wait. |
| `Connections` | 1 | Multiplexed connections (at least 1). Raise only when profiling shows one socket is saturated. |
| `DedicatedPool` | Unlimited total, four idle | Limits and idle retention for dedicated leases; see below. |
| `ConnectionMaxLifetime` | `null` (off) | Replaces aged multiplexed connections and closes aged idle dedicated connections; see [Maximum connection lifetime](#maximum-connection-lifetime). |
| `ConnectionMaxLifetimeJitter` | Zero | Random additional lifetime per connection, between zero and this duration. |
| `Database` | 0 | Logical database. |
| `LibraryName` | `"Respire"` | Library identity in `CLIENT LIST` / `CLIENT INFO`. Set `null` to disable library metadata. |
| `LibraryVersion` | `null` (Respire's package version) | Library version in `CLIENT LIST` / `CLIENT INFO`. |
| `Protocol` | `Auto` | See [Protocol negotiation](#protocol-negotiation). |
| `AllowAdmin` | `false` | Set `true` only for callers allowed to run high-risk commands such as `FLUSHDB`, `FLUSHALL`, and `CONFIG SET`. |
| `ConnectionIdleReadTimeout` | 3 × `CommandTimeout`, at least 30 s | Closes and reconnects a connection that receives nothing while replies are pending. See [Independent liveness bounds](#independent-liveness-bounds). |
| `GatheredWriteStallTimeout` | `null` (inherits `ConnectionIdleReadTimeout`) | See [Independent liveness bounds](#independent-liveness-bounds). |
| `MaintenanceNotifications` | `Auto` for Azure Managed Redis and Redis Cloud hosts, otherwise `Disabled` | See [Maintenance notifications](#maintenance-notifications). |
| `ClusterTopologyRefreshInterval` | 60 s | See [Cluster topology refresh](#cluster-topology-refresh). |
| `ReadFrom` | `Primary` | See [Read from replicas](#read-from-replicas). |
| `ReplicaRefreshInterval` | 1 s | See [Validation and staleness](#validation-and-staleness). |

Respire pipelines `CLIENT SETINFO LIB-NAME Respire` and `CLIENT SETINFO LIB-VER <package version>` with session setup commands. With the default `Protocol.Auto`, protocol negotiation completes first; metadata adds one round trip when there are no other session setup commands. With explicit RESP3, metadata is pipelined with `HELLO`. Explicit RESP2 connections also need one round trip when metadata is their only setup. Redis 7.2+, Redis 8.x, and Valkey expose these values as `lib-name` and `lib-ver`. Prerelease package versions retain their prerelease suffix; source commit metadata is omitted.

Wrappers can set `LibraryName = "Respire(se-compat)"`, and `LibraryVersion = "1.2.0"` to report their own version instead of Respire's. Names and versions must be nonempty and contain only ASCII characters from `!` through `~`. Set `LibraryName = null` to omit both commands for proxies that reject unknown `CLIENT` subcommands or close the connection when they receive them. Server error replies, including unsupported commands and ACL denials, do not fail the handshake. Transport failures still fail the connection. The authentication-only control connection omits this optional setup.

In configuration, set `LibraryName` to `null` or an empty string to disable metadata. Set `LibraryVersion` to `null` or an empty string to send Respire's package version. Omitting either key preserves the current value. `LibraryVersion` has no effect when `LibraryName` is `null`.

For expiring passwords or tokens, use a caller-owned [`IRespireCredentialProvider`](../guides/renewable-credentials.md). It supplies credentials to new connections and renews them on live ones through AUTH.

**Connect timeouts:**

- An expired `ConnectTimeout` throws `RespireTimeoutException` with `CommandName = "CONNECT"` and stage `Connecting`, including for dedicated connections. Catch it, not `OperationCanceledException`.
- Caller cancellation throws `OperationCanceledException` with the caller's token, and wins if both fire.
- The Redis handshake after TCP/TLS setup uses `CommandTimeout`.
- `ConnectTimeout` bounds each attempt, not a whole dedicated-connection rental. A pool replacement can trigger reselection, which never replays an admitted command. Cluster limits these retries; standalone and Sentinel rentals retry until success, cancellation, disposal, or a terminal failure.

## Maximum connection lifetime

Long-lived connections can stay pinned to an old backend behind DNS, a proxy, or a load balancer.
Enable periodic recycling to give new connections a chance to reach another backend:

```csharp
var options = new RespireOptions
{
    Endpoints = { new RespireEndpoint("cache.internal", 6379) },
    ConnectionMaxLifetime = TimeSpan.FromMinutes(30),
    ConnectionMaxLifetimeJitter = TimeSpan.FromMinutes(5),
};
```

Each connection receives its own deadline after its handshake succeeds. The example uses an age
between 30 and 35 minutes. Jitter is additive and uniformly distributed; it spreads replacement
attempts rather than synchronizing all sockets. `ConnectionMaxLifetime` must be at least one
millisecond. Jitter must be non-negative and requires a configured lifetime.

**Multiplexed connections** open and validate a replacement (fresh connect, DNS resolution,
TLS, authentication and tracking setup) before switching new commands to it. Platform DNS
caches and load-balancer policies still decide which backend the new connection reaches.
If setup fails, the old socket stays in use and the replacement is retried with jittered
exponential backoff from one second up to 30 seconds. Commands and streamed replies already
accepted by the old socket finish there without replay, so very slow replies can keep an old
socket open past its configured age. Client-side caches are flushed when the replacement takes
over.

Lifetime recycling replaces individual sockets. If the entire connection group retires
while a recycled socket is still draining, that socket gets a grace period based on
`CommandTimeout` (30 seconds when command timeouts are disabled), extended by maintenance
relaxation when enabled. A streamed reply can continue while its reader makes progress.
See [Redis Sentinel](#redis-sentinel) for how failover drains the group's current connections.

**Dedicated leases** (blocking, transaction, and upload) recycle only when idle or returned;
expiration never interrupts a blocking command or upload. Idle expiration applies even without
`DedicatedPool.IdleTimeout` and overrides `MinimumSize`.

The option covers multiplexed data connections and dedicated pools, including Cluster and
Sentinel data endpoints. Pub/sub and short-lived control connections are not recycled. When
lifetime is disabled it adds no overhead. Each recycle emits the `redis.client.connection.recycle`
metric (in `ConnectionBasic`) and the `ConnectionRecycled` information log event (142); closed
sockets report the `max_lifetime` close reason.

## Dedicated connection pools

Blocking commands, watched transactions, durability operations and streamed uploads rent
dedicated connections. Each pool creates them on demand. Configure its bounds with:

```csharp
var options = new RespireOptions
{
    DedicatedPool = new RespireDedicatedPoolOptions
    {
        MinimumSize = 2,
        MaximumSize = 32,
        MaximumIdle = 8,
        IdleTimeout = TimeSpan.FromMinutes(1),
    },
};
```

- `MaximumSize` limits connecting, rented, idle and closing connections together. A socket
  remains charged until receive/flush cleanup finishes. With no compatible idle connection
  or creation capacity, acquisition waits until capacity changes or the caller cancels.
  Retirement and client disposal release waiting acquisitions. The pool has no independent
  acquisition timeout: `ConnectTimeout` starts when connecting, and a command's server-side
  blocking timeout does not bound this queue. Pass a cancellation token with a deadline when
  all slots might be occupied by indefinitely blocking commands. An operation that supplies
  its own acquisition deadline, such as a streamed upload, retains that deadline.
  Waiters are not served in FIFO order, so a waiter can starve under sustained contention.
- `MaximumIdle` bounds retained idle connections across ordinary and streaming leases.
  Surplus returns close. It is independent of `MaximumSize`: eight idle slots do not limit
  the number of concurrently rented connections to eight. Zero disables idle reuse.
- `MinimumSize` is a floor for timed idle retirement, reached through demand; it does not
  prewarm connections or replace failed ones. It must be nonnegative, no larger than
  `MaximumIdle`, and no larger than a configured `MaximumSize`.
- `IdleTimeout` retires idle connections above that floor. Leased connections are never
  selected. The timer scans at this interval, so an idle connection normally closes between
  one and two intervals after return. The interval must be one millisecond to one day.
- `UnblockOnCancel` (default `false`) attempts `CLIENT UNBLOCK TIMEOUT` on a matching
  multiplexed connection, drains the blocked reply, and retains the dedicated connection.
  Failed cleanup falls back to discarding it after at most one second. See
  [blocking cancellation and its completion race](../guides/blocking-queues.md#cancellation).

Defaults are `MinimumSize = 0`, `MaximumSize = null`, `MaximumIdle = 4`, and
`IdleTimeout = null`: unlimited demand-driven creation, four retained idle connections,
and no timed retirement. Configure these through `RespireOptions` or its DI builder.

For WATCH-heavy workloads, configure both `MaximumSize` and `MaximumIdle` to control
connection churn and retain leases between bursts. See [WATCH cost and pool sizing](../guides/batches-and-transactions.md#watch-cost-and-pool-sizing)
for an example and the round trips that pool reuse cannot remove.

Limits apply per pool, not across the client or deployment. Each endpoint and replica role
can have its own pool, and after a failover or topology change the old pool drains while a
new one serves rentals. At the cap, an idle connection that cannot serve the request is closed
to make room for a new one; `MinimumSize` does not prevent this.

Avoid application dependencies that need another lease from an exhausted pool before an
existing operation can finish (for example, a streamed upload source that awaits another
dedicated operation on the same client with `MaximumSize = 1`). Reserve enough capacity or
use a separate client, and pass cancellation deadlines.

Use `respire.dedicated_pool.size` to observe occupied capacity and
`db.client.connection.count` with `db.client.connection.state=used` to observe ready leased
connections. Capacity waits and connection setup contribute to `db.client.connection.wait_time`.
See [connection metric semantics](../integrations/observability.md#dedicated-pool-metrics).

## TLS

Enable TLS with `UseTls = true`, a `rediss://` URI, or `ssl=true` in a StackExchange.Redis
connection string. Set `TlsOptions` to change certificate validation, protocols, or client
certificates. Without `TlsOptions`, Respire uses the endpoint hostname as the TLS target and
.NET's defaults for everything else.

### Certificate revocation

Respire does not check certificate revocation by default. The connection still validates the
certificate chain, expiry, and hostname, but it does not ask the certificate authority whether the
certificate was revoked. This is the .NET default (`X509RevocationMode.NoCheck`).

StackExchange.Redis checks revocation by default. Code moved from StackExchange.Redis does not
keep that check unless you turn it on.

Respire leaves it off because an online check contacts the certificate authority's CRL or OCSP
endpoint during the TLS handshake. That adds connect latency. When the endpoint cannot be reached,
for example in an isolated network or with a private CA that publishes no revocation data, the
handshake fails and the client cannot connect.

Turn the check on when the server uses a public CA and the application can reach its revocation
endpoints. Most managed Redis services use public CAs. In code:

```csharp
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

var options = new RespireOptions
{
    Endpoints = { new RespireEndpoint("cache.example.com", 6380) },
    UseTls = true,
    TlsOptions = new SslClientAuthenticationOptions
    {
        CertificateRevocationCheckMode = X509RevocationMode.Online,
    },
};
```

In a StackExchange.Redis connection string, add `checkCertificateRevocation=true`, which selects
`X509RevocationMode.Online`. In configuration, set `TlsOptions:CertificateRevocationCheckMode` to
`Online`. Use `Offline` to check only cached revocation data. Sentinel connections inherit the
setting unless `SentinelTlsOptions` replaces it.

When `TlsOptions.CertificateChainPolicy` is set, .NET uses that policy's `RevocationMode` instead
of `CertificateRevocationCheckMode`, so set revocation on the policy.

### Private certificate authorities

When the server certificate comes from a private CA, trust that CA for this client only, instead
of disabling validation:

```csharp
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

using var serverCa = X509Certificate2.CreateFromPemFile("server-ca.pem");
var chainPolicy = new X509ChainPolicy
{
    TrustMode = X509ChainTrustMode.CustomRootTrust,
    RevocationMode = X509RevocationMode.NoCheck,
};
chainPolicy.CustomTrustStore.Add(serverCa);

await using var redis = await RespireClient.ConnectAsync(new RespireOptions
{
    Endpoints = { new RespireEndpoint("cache.internal", 6380) },
    UseTls = true,
    TlsOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = chainPolicy },
});
```

The custom trust store replaces the system roots for this client. Respire still checks the chain,
expiry, and hostname. Set `RevocationMode` to `Online` only when the private CA publishes
revocation data the application can reach. Keep the CA certificate alive until the client is
disposed, and update it when the CA rotates. There is no connection-string option for a CA file.
Never use a `RemoteCertificateValidationCallback` that accepts every certificate.

### TLS setting mismatches

When a connection fails in a way that points to a TLS setting, Respire adds a hint to the
exception message and keeps the original failure as `InnerException`:

- TLS is on, but the TLS handshake fails before the server sends a certificate (it closes the
  connection, sends plaintext, or rejects the offered TLS versions or cipher suites). The message
  says the server may not have TLS enabled, and points to `TlsOptions.EnabledSslProtocols` and
  `TlsOptions.CipherSuitesPolicy` for a server that does use TLS.
- TLS is off, but the server closes the connection without a Redis reply, or answers with TLS
  data, during the Redis handshake. The message says the server may require TLS. A server that
  sends an error reply first, such as a protected-mode or client-limit rejection, gets no hint. The hint needs a Redis handshake command. With
  settings that send none during connect (for example RESP2 with no password, client name or
  library name), the failure surfaces on the first command without the hint.
- The server certificate does not match the expected host name. The message names that host and
  points to `sslHost` or `TlsOptions.TargetHost`. Set the target host when you connect by IP address
  or through an alias that is not on the certificate.

The exception type stays the same as without the hint, so `catch` blocks and retry classification
behave as before. Other failures, such as a refused connection or a timeout, keep their messages.

## URI query options

```text
redis://localhost:6379/0?clientName=checkout-api&connections=4&allowAdmin=false
```

| Parameter | Sets |
| --- | --- |
| `clientName` | `ClientName` |
| `connections` | `Connections` |
| `connectTimeoutMs` | `ConnectTimeout` |
| `commandTimeoutMs` | `CommandTimeout` |
| `connectionIdleReadTimeoutMs` (or `responseTimeoutMs`) | `ConnectionIdleReadTimeout`; `-1` disables it |
| `gatheredWriteStallTimeoutMs` | `GatheredWriteStallTimeout` (`-1` disables it) |
| `protocol` | `Protocol`: `auto`, `2`/`resp2`, or `3`/`resp3`, case-insensitive |
| `db` | `Database` (overrides the `/database` path segment) |
| `allowAdmin` | `AllowAdmin` |
| `cluster` (or `useCluster`) | `UseCluster` |
| `serviceName` (or `sentinelPrimaryName`), `sentinelUser`, `sentinelPassword`, `sentinelTls` | [Sentinel](#redis-sentinel) discovery |
| `keyPrefix`, `pubSubPrefix` | `KeyPrefix`, `PubSubPrefix` |

- `rediss://` enables TLS. Without a port, both schemes use 6379 (26379 with `serviceName`).
- Unix sockets: `unix:///path/to/redis.sock` (or `redis+unix://`), with `?db=N`.
- Unknown URI parameters, bad protocol values, and malformed or overflowing integers throw `RespireConfigurationException` naming the option. Parse errors use this exception for both URI and comma-delimited strings. Range checks still apply after parsing.
- `keyPrefix` sets the [default root key namespace](../commands/strings-and-keys.md#default-root-namespace); it does not prefix channels. `pubSubPrefix` sets the [root pub/sub namespace](../guides/pub-sub.md#explicit-pubsub-prefixes) for typed publish and subscribe; notification descriptors and Server PUBSUB queries use physical names.
- Both prefixes take percent-escaped UTF-8, decoded once (escape with `Uri.EscapeDataString`). Empty disables; the last repeat wins. For binary prefixes, set `RespireOptions.KeyPrefix` or `PubSubPrefix`.

## StackExchange.Redis connection strings

Respire accepts the StackExchange.Redis comma-delimited format:

```text
cache-a:6380,password=secret,ssl=true,defaultDatabase=2
```

Endpoints without an explicit port use 6379, or 6380 when TLS is enabled (`ssl=true`, or `sslHost` without `ssl=false`). Sentinel seeds use 26379 even when TLS is enabled. Explicit ports always take precedence.

| Endpoints | Meaning |
| --- | --- |
| `cache-a,cache-b,cluster=true` | Cluster seeds; discovered slot owners route later commands. |
| `sentinel-a,sentinel-b,serviceName=mymaster` | Sentinels used to find and validate the primary. |
| `cache-a,cache-b` | Rejected: standalone mode takes exactly one endpoint. |

The one-endpoint rule also applies to `RespireOptions.Endpoints` (throws `RespireConfigurationException`). One string cannot select both Cluster and Sentinel. An endpoint list never enables connection groups or continuous failover: use [`ConnectAnyAsync`](#connection-time-failover) or a [failover group](../guides/failover-groups.md).

| Option | Meaning |
| --- | --- |
| `user` (or `username`), `password` | Credentials. |
| `ssl` | Enables or disables TLS. |
| `sslHost` | TLS certificate/SNI target. Enables TLS unless `ssl=false`. |
| `sslProtocols` | Allowed TLS versions (format below). |
| `checkCertificateRevocation` | `true` selects online revocation checking; default off. See [Certificate revocation](#certificate-revocation). |
| `clientName` (or `name`) | `ClientName`. |
| `defaultDatabase` (or `db`) | `Database`. |
| `connectTimeout` | `ConnectTimeout` (ms). |
| `asyncTimeout` (or `syncTimeout`) | `CommandTimeout` (ms); `asyncTimeout` wins. |
| `abortConnect=false` | Accepted: `Create` connects lazily. `ConnectAsync` still waits for a connection. `abortConnect=true` is ignored with a warning; choose `ConnectAsync` for eager failure. |
| `channelPrefix` | `PubSubPrefix`, as literal text (unlike the percent-decoded `pubSubPrefix` alias). Last prefix option wins. |
| `keepAlive` | `TcpKeepAliveTime` in seconds; zero or -1 leaves the OS default. This configures TCP probes, not StackExchange.Redis's application-level heartbeat. |
| `connectRetry` | Positive `ReconnectPolicy.MaxAttempts`. Limits recovery attempts; does not retry initial connection setup. Exhausted command slots stay unavailable until the client is recreated. Omit for unlimited recovery. |
| `responseTimeout` | Positive `ConnectionIdleReadTimeout` (ms); `-1` disables it. Unlike StackExchange.Redis's obsolete option, this actively controls Respire's receive watchdog. |
| `configCheckSeconds`, `topologyRefreshSeconds` | `ClusterTopologyRefreshInterval` in seconds; zero disables periodic refresh. Applies only to Cluster routing. Last entry wins. |
| `maintNotifications` | `MaintenanceNotifications`: `Disabled`, `Auto`, or `Enabled` (case-insensitive). Enabled requires RESP3. |
| `maintRelaxedTimeout`, `maintRelaxedWindowMax` | `MaintenanceRelaxedTimeout` and `MaintenanceWindowTimeout` in seconds, from 1 through 86400. |
| `protocol` | `auto`, `2`/`resp2`, or `3`/`resp3`. |
| `allowAdmin`, `keyPrefix`, `pubSubPrefix` | As for URIs. |
| `cluster` (or `useCluster`) | Cluster mode. |
| `serviceName` (or `sentinelPrimaryName`) | Sentinel mode. |
| `sentinelUser`, `sentinelPassword` | Sentinel credentials; empty `sentinelPassword=` disables inherited auth. |
| `sentinelTls` | Sentinel TLS mode. |
| `sentinelSslHost` | Sentinel TLS target only. Enables Sentinel TLS unless `sentinelTls=false`; protocol and revocation settings stay inherited. |

- Values are trimmed and end at the next comma. To keep commas or leading and trailing spaces, double-quote the value: `password="p,ss word "`. Inside quotes, write a literal quote as `""`. A value that starts with `"` is always read as quoted, so an unquoted password cannot start with a quote.
- An endpoint directly after an unquoted `password` or `sentinelPassword` is rejected, because it is usually the rest of a password that contains a comma. Quote the password, or list endpoints before options. In a `redis://` URI, percent-encode the comma instead (`%2C`).
- `sslProtocols` takes pipe-separated enum names (`Tls12|Tls13`) or a numeric mask of defined bits (`15360`).
- `sslProtocols` and `checkCertificateRevocation` do not enable TLS and do nothing on plaintext.
- In Cluster mode, `sslHost` applies to every node. Use it only when every certificate covers that name.
- `sslHost`, `sentinelSslHost`, `sslProtocols`, and `checkCertificateRevocation` are not URI parameters; with `rediss://`, set `TlsOptions` and `SentinelTlsOptions` in code.
- Booleans accept `true`/`false`, case-insensitive; other values throw `RespireConfigurationException`.
- Omitted ports default to 26379 for Sentinel, otherwise 6380 with TLS or 6379 without TLS. Bracket IPv6 to add a port: `[::1]:6380`.
- Comma-delimited strings accept unknown and client-specific options. `configChannel`, `tiebreaker`, `resolveDns`, `version`, `setlib`, `highPriorityThreads`, `preserveAsyncOrder`, `writeBuffer`, `defaults`, `highIntegrity`, `sharedSubscriptionConnection`, `tcpKeepAlive`, `maintMovingEndpointType`, and `maintPostEventRelaxed` are ignored. Respire uses its own defaults and discovery behavior. URI query parameters remain strict.
- Each ignored key logs warning `IgnoredConnectionStringOption` (141) once per client, without its value. Attach `LoggerFactory` to the parsed options before creating the client; parsing itself has no logger. Duplicate keys are deduplicated case-insensitively, and derived clients do not log again.
- `proxy=None` and an empty `tunnel=` are accepted. Other proxy/tunnel values and `$COMMAND=...` remapping are rejected because silently ignoring them could change routing or commands. Linux abstract Unix sockets (`!@name`) are rejected with a filesystem-socket alternative (`!/path`).
- All `RespireOptions.Parse` errors, including malformed URIs and endpoints, use `RespireConfigurationException` with the reason. Mapped-option errors identify the setting.

For example, an Azure portal string can be used unchanged:

```csharp
var options = RespireOptions.Parse(
    "example.redis.cache.windows.net:6380,password=secret,ssl=True,abortConnect=False")
    with { LoggerFactory = loggerFactory };
await using var redis = RespireClient.Create(options);
```

See the [StackExchange.Redis option reference](https://seredis.dev/Configuration.html) for original semantics.

## Protocol negotiation

| `Protocol` | URI | Behavior |
| --- | --- | --- |
| `Auto` (default) | `protocol=auto` | Sends `HELLO 3`. Falls back to RESP2 on the same connection only if the server reports unknown `HELLO` or `NOPROTO`. |
| `Resp2` | `protocol=2` | Skips `HELLO`. |
| `Resp3` | `protocol=3` | Requires RESP3. |

- No application command runs or is replayed during negotiation.
- Auth/ACL errors, malformed replies, disconnects, and timeouts fail the connection instead of falling back, so auth errors surface at connect time.
- Proxies with other unknown-command wording fail with the original error plus a compatibility hint; set RESP2 explicitly for them.
- `Auto` adds one `HELLO` round trip per new physical connection (not cached), which adds up in large pools and reconnect storms.
- RESP2 fallback logs at Information, RESP3 success at Debug, without credentials.
- Client-side caching requires RESP3. Sentinel discovery always uses RESP2.

:::caution Raw reply shapes
RESP3 returns maps, sets, doubles, booleans, and native nulls where RESP2 returns arrays, bulk strings, integers, or null arrays. Typed commands normalize both. Negotiation is per connection, so a pool can mix protocols and consecutive raw reads can change shape. Raw `RespireResult` consumers must handle both or set an explicit protocol.
:::

## Connection-time failover

Use `ConnectAnyAsync` to try independent deployments in priority order at startup:

```csharp
await using var redis = await RespireClient.ConnectAnyAsync([
    new RespireOptions
    {
        Endpoints = { new RespireEndpoint("redis-primary.internal", 6379) },
        Username = configuration["Redis:Username"],
        Password = configuration["Redis:Password"],
        ConnectTimeout = TimeSpan.FromSeconds(3),
    },
    new RespireOptions
    {
        Endpoints = { new RespireEndpoint("redis-secondary.internal", 6379) },
        Username = configuration["Redis:Username"],
        Password = configuration["Redis:Password"],
        ConnectTimeout = TimeSpan.FromSeconds(3),
    },
]);
```

Each candidate keeps its full options. Respire returns the first connected client and disposes failed ones. If all fail, it throws `RespireConnectionException` listing each attempt, with an aggregate inner exception. The returned client never switches deployments; for health-checked failover and failback, use a [failover group](../guides/failover-groups.md).

## Primary failover behind one address

Some deployments keep one address for the primary and move it to another server on failover, for
example an AWS ElastiCache replication group (cluster mode disabled) through its primary endpoint,
or any DNS-based failover. The old primary usually stays up as a replica, so a socket that still
reaches it answers every write with `READONLY`.

A standalone client treats a `READONLY` reply as a sign that its socket reached a demoted primary:

1. In the background, it opens a new connection to the configured endpoint. The connection
   resolves the host name again and repeats TLS, authentication and tracking setup.
2. It sends `ROLE` on the new connection. If the server reports `master`, or refuses `ROLE`, the
   new connection replaces the old socket. With more than one connection (`Connections`), every
   other socket opened before the failover is replaced the same way, because each still reaches
   the demoted primary. Commands already sent on an old socket finish there.
3. If the new connection still reaches a replica, or it cannot connect, the client keeps the old
   socket, which still serves reads.

After each attempt, whether it replaced sockets or kept them, the client waits before it tries
again after the next `READONLY` reply. The wait starts at one second, doubles after each attempt
up to 30 seconds, and returns to one second when more than 30 seconds pass after a wait ends
without another attempt. `READONLY` replies on other sockets while an attempt runs join that
attempt.

The `READONLY` reply that started the replacement still reaches the caller. With a
[retry policy](../guides/command-retries.md) that selects `READONLY`, the retry waits for the
replacement and then runs on a new socket; this applies to batches, transactions without `WATCH`,
scripts and functions too.
Without one, later commands use the new sockets.

Respire logs the Warning event `ConnectionReplacedAfterReadOnly` (147) for each replacement, and
`ReadOnlyReplacementDeferred` (145) when the endpoint still reaches a replica or the new
connection fails. Client-side caches are flushed when a replacement takes over, as with
[lifetime recycling](#maximum-connection-lifetime).

Limitations:

- Platform DNS caches decide what the new connection reaches. Until the record and those caches
  are updated, writes keep failing and each attempt only logs `ReadOnlyReplacementDeferred`.
- A standalone client pointed at a replica on purpose gets `READONLY` for every write. It opens
  at most one extra connection per backoff interval to check `ROLE`; while writes keep failing,
  that interval grows to 30 seconds. If the replica refuses `ROLE`, the client replaces its socket
  at the same bounded rate.
- A second failover that follows a replacement within the current wait is handled only once the
  wait ends; until then writes fail with `READONLY`.
- Dedicated connections (blocking commands, watched transactions and uploads) are not replaced,
  and a watched transaction is never retried. Pub/sub connections receive no `READONLY` replies.
- Sentinel and Cluster clients use their own discovery instead: see [Redis Sentinel](#redis-sentinel)
  and [Cluster primary changes](#cluster-primary-changes).

## Connection state

`IsConnected` reports availability. `ConnectionStateChanged` raises transition events:

```csharp
redis.ConnectionStateChanged += change =>
    logger.LogInformation(
        change.Error,
        "Redis endpoint {Endpoint} is {State}",
        change.Endpoint,
        change.State);
```

Respire reconnects in the background to the same deployment, and resubscribes pub/sub subscriptions. An optional `ReconnectPolicy` bounds and delays [Sentinel fallback](../guides/reconnect-policy.md#sentinel-discovery-fallback) (one budget per resolution, also used by event monitors) and [Cluster node, topology, and seed fallback](../guides/reconnect-policy.md#cluster-discovery-fallback) (one budget per discovery round).

## Cancellation and timeouts

Cancelling a token abandons the wait; it cannot guarantee the server did not execute a command already written. Variadic `params ReadOnlySpan<T>` commands take a token on sibling overloads for a collection or a single item: `DeleteAsync(keys, cancellationToken)` or `DeleteAsync("key", cancellationToken)`.

`RespireTimeoutException.Timeout` reports the budget that expired:

- **Command response:** treat writes as possibly executed; design retries around idempotency.
- **Replica function propagation** (distinct message): the function stayed missing on the replica. Check replication and replica health. `CommandTimeout` cannot extend the five-second ceiling (see [Consistency](#consistency)).

`Diagnostics` captures the stage, endpoint, process-local `ConnectionId`, `ServerClientId` (if known), outstanding replies and bytes, unwritten bytes, time since last read and write, thread-pool counts, and a hint. It contains no keys, values, or credentials. See [timeouts and thread-pool starvation](../guides/timeouts.md) for how to read each field.

```csharp
try
{
    await redis.GetStringAsync("session:123");
}
catch (RespireTimeoutException error)
{
    var snapshot = error.Diagnostics;
    Console.WriteLine($"{snapshot.Stage}: {snapshot.Endpoint}, pending bytes={snapshot.PendingWriteBytes}");
    Console.WriteLine(snapshot.Hint);
}
```

| Stage | Meaning |
| --- | --- |
| `Connecting` | Waiting for a connection or its setup. |
| `WaitingForCapacity` | Not enqueued. |
| `Buffered` | Queued, not written. Not safe to retry: it can still be sent after cancellation or timeout. |
| `Writing` | Partially written. |
| `AwaitingReply` | Written; a successful write does not prove execution. |

- A partial write stays ambiguous for non-idempotent commands.
- Counters are best-effort. Null fields mean no connection or measurement was available. Application-created exceptions have no snapshot unless they wrap one.
- Hints are not root causes. Check blocking code, SLOWLOG, payload sizes, and network before changing timeouts or thread-pool settings.

:::warning Do not block on a result inside a Respire continuation
`.Result`, `.Wait()`, or `GetAwaiter().GetResult()` on a pending command inside another command's continuation can stall, because replies on one connection arrive in order behind that continuation. After [`StalledDeliveryThreshold`](#command-continuations) Respire delivers them on another thread and logs a warning. Use `await` instead.
:::

Redis error replies throw `RespireServerException` with `Code`, `CommandName`, and `IsTransient` (true for `LOADING`, `BUSY`, `CLUSTERDOWN`, `TRYAGAIN`, `MASTERDOWN`). Use `RespireErrorCodes` in retry policies.

### Unknown commands

An older or managed server rejects a command it does not have with `ERR unknown command` or `ERR unknown subcommand`. Redis 6.2 and earlier reject a subcommand with `ERR Unknown subcommand or wrong number of arguments`, which they also send for a known subcommand given the wrong number of arguments. For Redis and Valkey core commands, `RespireServerException.ToString()`, which most loggers write, adds a line naming the releases that introduced the command:

```text
Respire.RespireServerException: ERR unknown command 'HSETEX', with args beginning with: 'key'
Server support: HSETEX was introduced in Redis 8.0.0 and Valkey 9.0.0. The server may be older, or it may disable or rename the command.
```

Valkey began as a fork of Redis 7.2.4, so a command Valkey inherited from Redis is reported from Valkey 7.2.5, its first stable release.

`Message` stays exactly as the server sent it, so error trackers group the failure as before. Module commands, such as `JSON.*` and `FT.*`, and commands that only KeyDB or Dragonfly provide get no support line.

### Exception endpoint context

Every public Respire exception inherits `RespireException.Endpoint`, a nullable `RespireEndpoint` containing the host and port (or Unix socket address). Use this property instead of parsing an exception message. `null` means no single endpoint is known; failures covering several connection candidates do not select one candidate's endpoint. A populated endpoint does not prove that a command was submitted or executed.

What the endpoint identifies:

- **Server and protocol errors** (including batch, transaction and `EXEC` results, and streamed replies): the server that sent the reply.
- **Connection, authentication and handshake failures**: the endpoint of that connection.
- **Timeouts**: `Diagnostics.Endpoint`, or the wrapped Respire exception's endpoint.
- **Sentinel failures**: the reporting Sentinel for query failures; the resolved data node for primary connection and `ROLE` validation failures.
- **`MOVED`/`ASK` errors**: the server that returned the redirect, not its destination.
- **Retries**: the endpoint of the failed attempt.
- **Failures across several candidates** (Cluster seeds, replica selection, Sentinel discovery, Cluster discovery exhaustion): `null`. Inspect the inner exceptions, including nested `AggregateException` instances, for each candidate.

Native framework exceptions such as cancellation or socket errors keep their own types and have no `Endpoint`. Exception constructors do not copy the endpoint from an inner exception. Application code can attach known context when constructing an exception:

```csharp
var failure = new RespireConnectionException("Redis connection failed.")
{
    Endpoint = new RespireEndpoint("redis.example", 6380)
};
```

### Client-side cross-slot validation

By default in Cluster mode, keys in one multi-key command must share a slot after key prefixing.
A local mismatch throws `RespireCrossSlotException` before sending or enqueueing the
command, including raw commands and MGET cache hits. `CommandName`, `ExpectedSlot`,
and `ConflictingSlot` identify the rejected command and first detected slot conflict.
Give every key the same nonempty hash tag, such as `{order:42}:items` and
`{order:42}:total`; a hash tag in the client prefix also affects placement.
A rejected command does not occupy a batch/transaction entry or pin its slot.

The exception retains no keys by default. For a diagnostic session, explicitly set
`RespireOptions.IncludeCrossSlotKeyContext = true` to capture `ConflictingKeyHex`:
an owned hex representation of the conflicting physical key (including its prefix).
Hex is reversible and may reveal secrets or personal data. This property stays out
of the exception message and telemetry tags; keep it out of general application logs.
Respire's existing telemetry does not collect command text, and this opt-in does not
enable command logging.

Catch `RespireCrossSlotException` separately when handling local input validation.
It is not a `RespireServerException` and built-in retries do not retry it. Genuine
Redis `CROSSSLOT` replies still throw `RespireServerException` with
`Code == RespireErrorCodes.CrossSlot`. Error metrics classify local rejection as
`validation`, omit the server endpoint and `db.response.status_code`, and continue
to classify server replies as `server` with the `CROSSSLOT` status code.

### Splitting cross-slot commands

Set `RespireOptions.SplitCrossSlotCommands = true` to split immediate `MGET`, `MSET`,
`DEL`, `UNLINK`, `EXISTS`, and `TOUCH` requests by their physical hash slot:

```csharp
await using var redis = await RespireClient.ConnectAsync(new RespireOptions
{
    UseCluster = true,
    Endpoints = [new("localhost", 7000)],
    SplitCrossSlotCommands = true,
});
await redis.Strings.SetManyAsync(("{customer:1}:name", "Ada"), ("{customer:2}:name", "Grace"));
var names = await redis.Strings.GetManyAsync("{customer:2}:name", "{customer:1}:name");
// names: ["Grace", "Ada"]
```

This opt-in applies to the typed facets and immediate catalog, raw, and interpolated
Execute APIs. Groups run concurrently, including separate slots owned by the same
node. `MGET` restores input order and preserves duplicates and nulls; `MSET` succeeds
only if every group returns OK; the other commands sum their integer replies.
Same-slot requests remain one command. Prefixes and hash tags determine the physical slots.

**Cross-slot requests are not atomic.** In particular, part of an `MSET` can succeed
before another group fails. Reads across slots are not a single consistent snapshot.
`MSETNX`, set algebra, scripts, transactions, deferred batches, and fire-and-forget
requests keep their existing single-slot restrictions. `JSON.MGET` is not split.

Each group uses the normal slot routing, MOVED/ASK recovery, configured retries,
reconnect backlog, read preference, and cache fences. A retry affects only that group;
successful groups are not replayed by the splitter. Typed `MGET` retains per-key caching.
Command hooks run once for the whole logical call, with completion after all groups finish.
The splitter starts one operation per distinct slot without a separate concurrency cap.
Each operation still obeys the connection's in-flight and backlog limits. For large key
sets, submit smaller batches to bound pending operations and share capacity with other callers.

If a group fails, the call joins all outstanding groups and throws
`RespireClusterPartitionException`, exposing `CommandName`, `Slot`, the known failed
`Endpoint`, and the underlying exception. If several groups fail, one failure is surfaced;
no partial result is returned. Route discovery failures may have no single known endpoint.
The exception does not enumerate successful slots, and a failed slot may still have applied
its write if the reply was lost. Reconcile application state before attempting compensation.
Caller cancellation remains `OperationCanceledException`; cancellation cannot roll back
commands already accepted by a node. Do not blindly retry an entire failed write request.

## Independent liveness bounds

`ConnectionIdleReadTimeout` aborts a connection when replies are pending and no bytes arrive. The connection then reconnects like after any other transport failure. This catches connections that look open but are dead: a half-open TCP connection, a flow silently dropped by a NAT or load balancer, or a stalled proxy. Without it, every command on such a connection times out until the operating system notices, which can take minutes.

The watchdog is on by default. When you do not set it, it is three times `CommandTimeout`, and at least 30 seconds; the default `CommandTimeout` of 10 seconds gives 30 seconds. Disabling `CommandTimeout` (`null`) also disables the default watchdog. Set `ConnectionIdleReadTimeout` to a value to override the default, or to `null` to turn it off. In configuration, a `ConnectionIdleReadTimeout` key set to `null` or an empty string turns it off; omit the key to keep the default.

The watchdog only runs while replies are pending, so idle connections and Pub/Sub subscribers are not affected. Blocking commands (`BLPOP`-style waits), `WAIT`/`WAITAOF`, and paused stream consumers do not trip it. A single non-blocking command that keeps the server busy for longer than the bound, such as a long script or a `FLUSHALL` on a large database, does trip it: the connection closes, and its other pending commands fail. Raise the bound, or `CommandTimeout`, if your workload sends such commands. A per-call `CommandTimeout` on a server-node command, such as `RespireMigrateOptions.CommandTimeout`, sets the default watchdog of that call's connection from the per-call value, so a shorter per-call timeout can also lower it.

`GatheredWriteStallTimeout` bounds how long a large binary SET that sends caller memory directly can stall.

| GatheredWriteStallTimeout | Borrowed-write behavior |
| --- | --- |
| `null` (default) | Inherits `ConnectionIdleReadTimeout`, including its default; both null disables both bounds. |
| Finite, at least 1 ms | Uses this write budget regardless of the receive budget. |
| `Timeout.InfiniteTimeSpan` | Disables only the write bound. |

```csharp
var options = new RespireOptions
{
    Endpoints = [new("localhost", 6379)],
    ConnectionIdleReadTimeout = TimeSpan.FromSeconds(30),
    GatheredWriteStallTimeout = TimeSpan.FromSeconds(5),
};
```

- DI and Aspire options expose both. Zero, sub-millisecond, and negative values (other than URI `-1`) are rejected.
- A paused bulk-stream consumer suppresses only receive checks. New commands do not postpone a stall.
- Maintenance windows relax enabled bounds to `MaintenanceRelaxedTimeout`.

:::warning Write stalls
A write stall closes the whole connection, failing other pending commands. Redis may have executed part or all of the SET. Cancellation does not abandon an accepted frame: keep binary input unchanged until the call completes, even if it throws. With the write bound disabled, a stalled peer can hold caller memory until the socket fails or the client is disposed. See [large binary SET ownership](../commands/strings-and-keys.md).
:::

## Maintenance notifications

Maintenance notifications let Respire relax timeouts and reconnect proactively during server maintenance. They are on (`Auto`) by default when every configured endpoint is a hosted service known to send them, and off (`Disabled`) everywhere else:

| Host suffix | Service |
| --- | --- |
| `.redis.azure.net`, `.redisenterprise.cache.azure.net`, `.redis.chinacloudapi.cn`, `.redis.usgovcloudapi.net`, `.redis.sovcloud-api.de`, `.redis.sovcloud-api.fr` | Azure Managed Redis |
| `.redislabs.com` (including `.cloud.redislabs.com`), `.cloud.redis.io` | Redis Cloud |

Those services can announce planned maintenance, so turning notifications on there gives a smooth handoff without configuration. `Auto` is safe when a service does not send them yet: an unknown-command reply turns the feature off for that connection, and the connection keeps working. Self-hosted Redis, Valkey and Garnet do not know the command, so the default stays `Disabled` for any other host, and for a mix of hosted and other endpoints. Matching uses the configured endpoint host names only, and nodes that Cluster or Sentinel discovery finds use the value chosen from those configured endpoints. Connecting to a hosted service through an IP address or a private DNS alias keeps `Disabled`; set the option yourself in that case. A `ConnectionFactory` does not change the match: a configured hosted host name selects `Auto` even when the factory supplies a tunnel stream, so set `Disabled` explicitly if the tunnel should not negotiate notifications. When the default selects `Auto`, a `NOPERM` reply from an account that may not run `CLIENT MAINT_NOTIFICATIONS` also turns the feature off for that connection instead of failing it.

Set `MaintenanceNotifications` explicitly to override the default, for example `Disabled` to turn the feature off on a hosted service, or `Auto` for a self-hosted Redis Software deployment:

```csharp
var options = new RespireOptions
{
    Endpoints = { new RespireEndpoint("cache.internal", 6379) },
    MaintenanceNotifications = RespireMaintenanceNotificationMode.Auto,
    MaintenanceRelaxedTimeout = TimeSpan.FromSeconds(30),
    MaintenanceWindowTimeout = TimeSpan.FromSeconds(60),
};
```

| Option | Default | Meaning |
| --- | --- | --- |
| `MaintenanceNotifications` | `Auto` for the hosted services above, otherwise `Disabled` | `Disabled`: no handshake. `Auto`: sends `CLIENT MAINT_NOTIFICATIONS ON` on RESP3; an unknown-command `ERR` disables it for that connection (as does `NOPERM` when `Auto` comes from the hosted default), other errors fail setup. `Enabled`: requires RESP3 and an acknowledgement. |
| `MaintenanceRelaxedTimeout` | 30 s | Minimum timeout during a window (1 ms to 1 day). |
| `MaintenanceWindowTimeout` | 60 s | Maximum window length (1 ms to 1 day). |

Auth/ACL errors, malformed replies, timeouts, and transport failures always fail setup. Servers that accept but never send notifications keep normal timeouts.

**Timeout relaxation:**

- `MIGRATING`, `FAILING_OVER`, and `SMIGRATING` relax the connection until completion or `MaintenanceWindowTimeout`. `MOVING` relaxes it until its grace period or the window, whichever is shorter.
- Commands use the greater of their timeout and `MaintenanceRelaxedTimeout`, measured from their original start. Already-expired commands are not revived; when the window ends, old commands can time out at once.
- Cancellation still applies; null timeouts stay unlimited. Up to 256 overlapping operations are tracked per connection.

**MOVING handoff** (multiplexed connections):

1. Respire connects and handshakes with the announced endpoint (or re-resolves the configured host if none is given).
2. New commands, and unaccepted ones (keeping their timeout), move to the new sockets. `CLIENT ID` and credential-renewal `AUTH` never move.
3. Accepted commands drain on the old sockets.

Respire uses the advertised grace period, capped at one day (86,400 seconds), as the shared budget for target retries and draining accepted commands on old sockets. The budget starts when Respire receives the `MOVING` notification. `MaintenanceWindowTimeout` limits timeout relaxation separately. If the target stays unreachable through the deadline, Respire keeps using the current sockets and reconnects normally when they close. A handshake that finishes after the deadline still switches to the new sockets. Respire closes the old sockets immediately, fails any accepted commands still pending there, and logs a warning.

**Cluster slot migrations:** `SMIGRATED` updates slot ownership when the source still owns the slots. Dropped or missing notifications fall back to `MOVED` redirects and [topology refresh](#cluster-topology-refresh); skips count in `respire.cluster.slot_migrations.skipped`. Disposal waits for running topology callbacks, such as `ConnectionStateChanged` handlers, so keep them short.

Enabling the option does not add server support; see [Redis smart client handoff](https://redis.io/docs/latest/develop/clients/sch/) (Redis Cloud/Software) and [maintenance diagnostics](../integrations/observability.md#maintenance-notifications).

## Redis Cluster endpoint identity

With `UseCluster = true`, nodes connect through the preferred endpoint from `CLUSTER SLOTS`. Announced `ip` and `hostname` are aliases (hostnames case-insensitive), so redirects and seeds reuse existing connections. Node IDs distinguish a reassigned endpoint. Aliases do not change a connection's TLS/SNI name; set `TlsOptions.TargetHost` when certificate identity differs.

A seed endpoint can be a name that is not itself a node, such as a load balancer, a Kubernetes service or a cloud configuration endpoint. Once a discovered primary has connected, the next topology discovery closes that seed's connection, and key-less commands go to a discovered primary. The periodic refresh (`ClusterTopologyRefreshInterval`, 60 seconds by default) runs that discovery; with it disabled, the seed connection stays open until a `MOVED` redirect or a primary disconnect triggers one. Respire keeps the seed address and dials it again only when discovery through the known nodes fails.

A primary that announces the unspecified address (`0.0.0.0` or `::`), usually because `cluster-announce-ip` is not set in a container, is reached through the host that answered `CLUSTER SLOTS`, and Respire logs the `ClusterUnspecifiedAddressReplaced` warning. A replica that announces it is reached through its announced `hostname` or `ip` when the node reports one, otherwise through the host that answered, without a warning. A `MOVED` or `ASK` redirect to an unspecified address is not followed: the command fails with the server's redirect error.

Some proxies and load balancers answer `MOVED` or `ASK` with their own address and then close the connection. When a redirect points back at the endpoint that sent it, Respire stops using that connection and resends the command on another one. With one connection per node, the resend waits for the replacement to connect. Commands already sent on the old connection finish first. Each such redirect still counts toward the redirect limit.

## Cluster topology refresh

`ClusterTopologyRefreshInterval` (default 60 s, minus up to 10% jitter) sends one `CLUSTER SLOTS` to one node, starting after the first connection. Lengthen it on large fleets. `null`, `TimeSpan.Zero`, or `Timeout.InfiniteTimeSpan` disables only the timer; these fixed triggers remain:

| Trigger | Timing |
| --- | --- |
| Primary connection lost | At most once per second. |
| `MOVED` redirect | Debounced 5 s; reuses a refresh from the last 5 s. |
| Failed refresh | Backoff 5–60 s until success; other refreshes wait for it. |

Concurrent triggers share one refresh, bounded to 60 s. Failed discovery keeps the last slot map; a partial reply (for example `cluster-require-full-coverage no`) updates only covered slots. Replicas serve as refresh fallbacks; commands use primaries unless a [read policy](#read-from-replicas) says otherwise.

## Cluster primary changes

A keyed command that gets `READONLY` refreshes `CLUSTER SLOTS` (within `ConnectTimeout`) and retries on the new owner, sharing the five-retry redirect budget. If discovery fails or finds the same node, the `READONLY` error is returned, also for keyed fire-and-forget commands. Caller cancellation cancels recovery. This covers immediate, raw, fire-and-forget, batch, blocking, and tracked script commands.

- Transactions retry only when a queue error aborted the whole transaction; executed results are never replayed.
- Watched transactions throw `RespireTransactionRetryException` on `MOVED`, `ASK`, or `READONLY` and never replay on another connection. Restart WATCH and re-read inputs.
- `NoRedirect`, slotless commands, and standalone clients are unaffected.

## Non-zero databases in Valkey Cluster

1. Use Valkey 9+ (Redis Cluster and older Valkey support only database `0`).
2. Raise `cluster-databases` on every node (default `1`; the standalone `databases` setting does not apply).
3. Grant `INFO` and `SELECT`.
4. Set `UseCluster = true` and `Database`.

Every new connection checks `INFO SERVER` before `SELECT`, adding sequential round trips. Database `0` and standalone skip the check.

- An incompatible server throws `RespireConfigurationException` at connection setup, naming server, version, and mode. It stops setup even if a later seed is compatible, and is never treated as transient.
- Auth errors, denied commands, and out-of-range databases fail setup; Respire never falls back to `0`.
- In background recovery, command sockets report failures through `ConnectionStateChanged`; pub/sub recovery only logs them, so configure logging.
- Slots depend on key bytes, not the database. Pub/sub is not isolated by database. Use one client per database; do not send raw `SELECT`.

See Valkey's [SELECT](https://valkey.io/commands/select/) and [Cluster specification](https://valkey.io/topics/cluster-spec/).

## Redis Sentinel

Set `SentinelPrimaryName` to discover the primary through Sentinel. To manage Sentinel itself, see [Sentinel administration](../guides/sentinel-administration.md).

```csharp
await using var redis = await RespireClient.ConnectAsync(new RespireOptions
{
    Endpoints = { new RespireEndpoint("sentinel-1", 26379) },
    SentinelPrimaryName = "mymaster",
    Password = configuration["Redis:Password"],
    SentinelPassword = configuration["Redis:SentinelPassword"],
});
```

```csharp
await using var redis = await RespireClient.ConnectAsync(
    "redis://:redis-password@sentinel-1?serviceName=mymaster&sentinelPassword=sentinel-password");
```

**Authentication and TLS:**

- Sentinel inherits primary credentials. `SentinelPassword = string.Empty` (or empty `sentinelPassword=`) disables them for Sentinel only.
- Sentinel inherits TLS. Override with `SentinelUseTls` and `SentinelTlsOptions`; `sentinelTls=false` gives plaintext Sentinel with a `rediss://` primary.
- Discovery uses RESP2, so older Sentinels work with RESP3 primaries.

**Discovery:**

- Configured Sentinels are tried in order, then up to 64 peers learned from `SENTINEL SENTINELS`. Respire moves on when discovery times out, returns invalid data, or names a primary it cannot reach.
- `Create` performs no I/O; the first operation discovers the primary.
- Every data connection must confirm that it reached the primary; replicas and malformed replies are rejected. Respire checks `ROLE` first. If the data credentials may not run `ROLE` (`NOPERM`, or the command is renamed), Respire reads the `role:` field of `INFO replication` instead. If `INFO` is denied as well, or its reply has no `role:` field, Respire trusts the primary Sentinel named and logs `SentinelPrimaryRoleUnverified` once. Without either command, Respire cannot detect a demoted primary by probing; it still fails over on `READONLY` replies, disconnects, and Sentinel events. Grant `ROLE` (or `INFO`) to the data credentials, for example `+role +info`.
- Discovery has its own deadline; connection setup gets a fresh `ConnectTimeout`. See the [Sentinel client specification](https://redis.io/docs/latest/develop/reference/sentinel-clients/).

**Failover:**

- A disconnect, `READONLY` (also inside EXEC, script, and fire-and-forget replies), or replica `ROLE` retires the primary; the next operation rediscovers and revalidates.
- With maintenance notifications disabled, the old group's current connections stop accepting new work and drain accepted commands without a fixed deadline. `CommandTimeout` can end the caller's wait while its reply is still pending. A transport failure or the [response watchdog](#independent-liveness-bounds) can still close the socket.
- On connections that negotiated maintenance notifications, a retirement `PING` barrier gives pending notifications a chance to reach the client. The barrier has a `ConnectTimeout` budget. If it fails, Respire gives accepted commands a drain grace period of `CommandTimeout` (30 seconds when command timeouts are disabled), extended to at least `MaintenanceRelaxedTimeout`. A streamed reply can continue past this grace period while its reader makes progress.
- Ambiguous writes and WATCH state are never replayed. Start a new watched transaction.
- Interrupted cached MGET/HMGET reads refetch from the new primary. Subscriptions reconnect and report a delivery gap; missed messages are lost. Explicit server connections stay pinned.
- `Endpoint` throws `InvalidOperationException` until the first primary is validated (or after failed discovery); it never returns a Sentinel address.
- `ConnectionStateChanged` reports changes; disposal does not wait for a running observer. `respire.sentinel.failover` counts primary changes (`server.address`, `server.port`). `respire.sentinel.generations.retired` counts primaries still draining. Steady growth can indicate stuck work.

**Event monitors:** after the first validated primary, Respire subscribes to `+switch-master`, `+sdown`, and `+odown` on each Sentinel, costing one extra TCP connection each. Events trigger rediscovery confirmed by `ROLE`, at most once per 100 ms. Monitors reconnect under `ReconnectPolicy` (`respire.reconnect.scope = sentinel-monitor`), and a monitor reconnect or delivery gap triggers one rediscovery. Failed event-driven rediscovery retries with backoff (up to 30 s apart without a policy, or `MaxAttempts`). Disposal waits up to 10 s for monitor work.

:::caution Grant SENTINEL MASTER
Discovery reads `SENTINEL MASTER` for `config-epoch` so a stale Sentinel cannot roll the client back. Without it, Respire falls back to `ROLE` checks, warns once, and cannot reliably order repeated failovers (A→B→A, then a delayed A→B). Grant `SENTINEL MASTER` to the Sentinel credentials.
:::

## Read from replicas

Replica sources: `ReplicaEndpoints` (standalone; `Endpoints` still holds one primary, not with `UseCluster`), `SENTINEL REPLICAS` from the first well-formed Sentinel reply, or Cluster slots. A `ReadFrom` other than `Primary` without one throws `RespireConfigurationException`.

Set `EnableReplicaRedirects = true` to advertise `CLIENT CAPA REDIRECT` on standalone and
Sentinel command connections. This is opt-in because the server can direct a command to a
different endpoint. Unsupported-command and ACL errors during capability negotiation are
ignored, so Redis and older compatible servers keep their existing behavior.

**Trust boundary:** the server chooses each redirect target, and Respire sends the configured
authentication credentials to allowed targets using the configured TLS settings. Set
`ReplicaRedirectValidator` to restrict destinations before Respire creates a target pool,
opens a connection, or sends AUTH. The callback runs on every hop for ordinary commands,
scripts, and retry-enabled dispatch. For example:

```csharp
var options = new RespireOptions
{
    Endpoints = [new("replica.example", 6379)],
    EnableReplicaRedirects = true,
    ReplicaRedirectValidator = endpoint =>
        endpoint.Port == 6379 &&
        string.Equals(endpoint.Host, "primary.example", StringComparison.OrdinalIgnoreCase),
};
```

The callback receives the parsed server host and port **before address mapping and DNS
resolution**. IPv6 hosts have no brackets; a redirect with an omitted host uses the source
host. Return `false` to fail the command with `RespireException`; its `Endpoint` identifies
the rejected destination. A callback exception also fails closed with `RespireException`
and preserves the cause in `InnerException`. Neither failure is retried by `RetryPolicy`.
Callbacks may run concurrently and should return promptly. Configure this runtime callback
on `RespireOptions` or the DI options builder; it cannot be set through configuration text.
It applies only to replica `REDIRECT`, not Cluster `MOVED`/`ASK` or other discovery.

With a null validator (the default), enabling replica redirects trusts every server-selected
destination. A compromised or misconfigured replica can direct credentials to an unintended
host. Endpoint validation constrains the advertised name and port; TLS authenticates the
connected peer according to your TLS settings, and network egress controls constrain the
addresses the process can reach. Use these together: a hostname check does not pin DNS
results or constrain custom address mapping, and TLS alone does not restrict destinations.
Leave redirects disabled and configure the primary directly when you cannot grant that trust.

Valkey returns `REDIRECT host:port` when a command belongs on its primary. Respire follows
these replies for individual buffered commands, including keyless writes such as `FLUSHDB`.
Redirects use the configured credentials, TLS, and database, and share a bounded redirect
count and command deadline. No general retry policy is needed: the server rejected the
command before executing it. When a retry policy is configured, each attempt can follow
redirects within the original command deadline; transport failures still use the policy's
write-safety rules. Cluster continues to use its existing `MOVED`/`ASK` handling.

With client-side caching enabled, redirected reads can populate and hit the cache; the
target connection keeps delivering invalidations. The client keeps tracking connections to
up to eight redirect destinations. Adding or evicting a destination, or renewing
credentials, flushes the cache, and a destination disconnect invalidates the keys read
through it (see [invalidation flow](client-side-caching.md#invalidation-flow)). When all
eight are busy, a further destination uses a temporary connection and its reads are not
cached. Other redirected commands use temporary connections.

Read-policy connections send `READONLY` after successful capability negotiation. Read-only
commands, including `SCAN` and `RANDOMKEY`, can therefore keep using replicas and accept
replica staleness; writes always use the primary route. A primary-policy connection pointed
at a replica follows redirects for reads too, except server-cursor commands (`SCAN`, `HSCAN`,
`SSCAN`, and `ZSCAN`). These commands keep their selected server from the first page onward
and surface `REDIRECT` instead of moving a cursor. Use an explicit replica read policy to scan
the replica, or configure the primary endpoint to scan the primary.
Tracked distributed-cache and coordination scripts can follow redirects, including
`EVALSHA`/`NOSCRIPT` fallback. They capture the target's client identity before submission and
retain its connection through outcome classification and correction cleanup. Required
`CLIENT ID`/`CLIENT KILL` permissions must also be available on the target. Ordinary
`Scripts.ExecuteAsync` calls can follow redirects too.

Server-node operations, blocking commands, streamed payloads, connection-affine transactions,
and native lock release and extension are not automatically replayed. Batches
retain their existing per-command error behavior. Prefer a primary endpoint for these APIs.

The [Valkey capability documentation](https://valkey.io/commands/client-capa/) describes the
wire reply and `READONLY` behavior. The capability exists since Valkey 8.0; Valkey 9.2 extends
its handling of keyless commands.

| `RespireReadFrom` | Behavior |
| --- | --- |
| `Primary` (default) | Always the primary. |
| `Replica` | Fails when no validated replica is available. |
| `PrimaryPreferred` | Replica when primary connection acquisition fails. |
| `ReplicaPreferred` | Primary when replica selection fails. |
| `Nearest` | Lowest measured latency. |
| `AzAffinity`, `AzAffinityReplicasAndPrimary` | Zone-aware; see below. |

- `WithReadFrom` overrides per view and composes with `WithKeyPrefix`.
- Only catalog read-only commands (including blocking reads like `XREAD BLOCK` and fire-and-forget reads) follow the policy. Writes, custom commands, subscriptions, batches, and transactions use the primary.
- Without hedging, fallback happens during selection. With `EnableReplicaRedirects`, an explicit server rejection can also redirect an individual command before execution.
- Blocking reads rent a dedicated connection with no response timeout; replica connections validate `ROLE` first. Cancellation discards the connection. Removing a replica drains accepted blocking reads; disposal aborts them.
- For blocking reads, preferred policies can switch roles once after `LOADING`, `MASTERDOWN`, or `CLUSTERDOWN`, keeping the original error if no fallback connection is available. Cancellation never triggers fallback.

### Nearest reads

`Nearest` picks the eligible connection with the lowest `PING` latency (at most four probes per router, one per connection per second, estimates fresh for 10 s). Writes and unknown commands use the primary. It can return stale data, bypasses the client-side cache, and keeps cursors on their endpoint.

- Selection waits up to one second for samples and never queues a read behind an unanswered `PING`. Cancellation stops only that caller's wait. Unsampled candidates stay eligible. If every candidate has a pending probe, it throws a connection exception.
- A `PING` failure or ACL denial drops the estimate, not the candidate. Failed connections cool down for `ReplicaRefreshInterval` (replicas) or one second (primary, Cluster).
- Latency reflects queues and network, not replication lag. Linked replicas are still preferred.

### Latency tolerance bands

Set `ReplicaLatencyTolerance` to spread reads across similarly fast endpoints:

```csharp
var options = new RespireOptions
{
    Endpoints = [new("primary", 6379)],
    ReplicaEndpoints = [new("replica-a", 6379), new("replica-b", 6379)],
    ReadFrom = RespireReadFrom.ReplicaPreferred,
    ReplicaLatencyTolerance = TimeSpan.FromMilliseconds(1)
};
```

The option applies to Cluster, configured replicas and Sentinel discovery. Within the best
eligible role, replication-link and AZ tier, reads rotate among endpoints whose measured RTT
is at most `fastest RTT + tolerance`. The boundary is inclusive. AZ policies choose their
preferred tier first, so a faster remote replica cannot displace a healthy local replica.
`Nearest` includes the primary in its band. `PrimaryPreferred` still tries the primary first;
its replica fallback uses the band. Primary reads and writes keep their existing routes.

`null` (the default) preserves existing routing. Zero selects only fastest ties. Negative values
are rejected. Sampling uses the same bounded, advisory PING measurements as `Nearest`.
Unknown RTTs rotate only when no measured candidate exists in the preferred tier; unanswered
probes remain excluded. This option does not measure replication lag or provide read-your-writes consistency.

`RespireClient.GetReadRoutingSnapshot()` returns the last completed band selection's
`EligibleEndpoints`, policy, capture time and Cluster slot (null outside Cluster). It is
immutable, performs no I/O, and returns null before any band selection completes. Views share
the snapshot, and eligibility can change after capture as topology, health and RTT estimates
change.

### Hedged reads

:::warning Experimental API: RSP0003
This feature requires an explicit compiler opt-in and is outside the 2.0 compatibility promise.
See [RSP0003](../diagnostics/RSP0003.md) for the affected APIs and the exact `NoWarn` or `#pragma` opt-in.
:::

`HedgedReads` (off by default) sends a slow idempotent read to a second server; the first success wins, and both failing returns the original error.

```csharp
var options = new RespireOptions
{
    Endpoints = [new("primary", 6379)],
    ReplicaEndpoints = [new("replica", 6379)],
    ReadFrom = RespireReadFrom.ReplicaPreferred,
    HedgedReads = new RespireHedgedReadOptions
    {
        Delay = TimeSpan.FromMilliseconds(10),
        MaximumExtraLoadPercent = 5,
    },
};
```

| Option | Default | Meaning |
| --- | --- | --- |
| `Delay` | 10 ms | Wait after connection selection before hedging (1 ms to 1 min). Choose from observed latency; Respire does not track p95/p99. |
| `MaximumExtraLoadPercent` | 5 | Hedge-start cap (1–100), shared across views. At 5%, twenty eligible reads fund one hedge; at most one is stored. Bounds starts, not bytes or CPU. |

- `Primary` never hedges; `Replica` hedges only to replicas; other policies hedge to any different peer, keeping zone ranking. Cluster hedges stay within the key's current slot topology.
- Eligible: buffered idempotent catalog reads (`GET`, `MGET`, deterministic collection, geo, and stream range reads). Excluded: writes, scripts, random, cursors, blocking, batches, transactions, streamed, unknown.
- Hedging copies arguments and allocates. Losing requests are not cancelled; they keep their timeout and response slot.
- A replica hedge can return stale data even when the original targeted the primary.
- Metrics: `respire.read.hedge.sent`, `.won`, `.extra_load`.

### Validation and staleness

Replicas must report `ROLE` replica. Replicas with a `connected` link beat syncing ones; unlinked replicas are used only when no linked one exists, subject to `replica-serve-stale-data`.

Respire checks `ROLE` first. If the data credentials may not run `ROLE` (`NOPERM`, or the command is renamed), Respire reads the `role:` and `master_link_status:` fields of `INFO replication` instead. If `INFO` is denied as well, or its reply has no `role:` field, Respire trusts the configured or Sentinel-reported replica, treats its link as up, and logs `ReadReplicaRoleUnverified` once. Such a replica keeps serving reads after it is promoted, until it is removed from `ReplicaEndpoints` or Sentinel stops reporting it. Grant `ROLE` (or `INFO`) to the data credentials, for example `+role +info`.

`ReplicaRefreshInterval` (default 1 s) bounds staleness:

- A promoted node can serve reads for one interval (two under heavy load).
- Sentinel refreshes replicas once per interval, backing off up to 30 s during outages.
- A failing replica is skipped for one interval. `TimeSpan.Zero` revalidates every read.

A removed replica stops taking reads, then drains accepted commands. A stream with no data for 30 s (or `CommandTimeout`, if longer) fails. Disposal reports up to 64 retirement exceptions.

### Availability-zone affinity

Set `ClientAvailabilityZone` before connecting, then choose an affinity policy as the
default or through `WithReadFrom`:

```csharp
await using var client = await RespireClient.ConnectAsync(new RespireOptions
{
    Endpoints = [new RespireEndpoint("primary.example", 6379)],
    ReplicaEndpoints = [new RespireEndpoint("replica.example", 6379)],
    ClientAvailabilityZone = "eu-west-2a",
    ReadFrom = RespireReadFrom.AzAffinity
});
```

| Policy | Selection order |
| --- | --- |
| `AzAffinity` | Same-zone replicas, other replicas, primary |
| `AzAffinityReplicasAndPrimary` | Same-zone replicas, same-zone primary, other replicas, primary |

- Requires a nonempty `ClientAvailabilityZone` (ordinal, case-sensitive). Works with standalone, Sentinel, and Cluster.
- Linked replicas still beat unlinked ones.
- Zones come from Valkey's `availability_zone` (`HELLO` or `INFO SERVER`), captured per connection and refreshed on reconnect. RESP2 clients request `INFO SERVER` during the handshake. Missing metadata or ACL denial leaves the zone unknown; unknown zones fall into the other-replica tier, so Redis gets replica-first behavior.

### Cursor reads

`SCAN`, `HSCAN`, `SSCAN`, `ZSCAN`, and `ARSCAN` cursors are valid only on their issuing server. Typed `ScanAsync` methods pin each enumeration to one server; if it fails, they throw `RespireConnectionException`; start a new scan. Raw continuing cursors through `ExecuteAsync` throw the same after their pinned server leaves; restart at `0`. A raw `ARSCAN` always reselects.

### Consistency

Replica reads are stale and never read-your-writes. A replica disconnect does not flush the client-side cache.

A read-only function missing on a replica is reloaded on the primary and retried for up to five seconds (less with a shorter `CommandTimeout`; `null` does not disable it). Retries keep the read policy, so `Replica` never falls back to the primary. Exhaustion throws `RespireTimeoutException`; caller cancellation throws `OperationCanceledException`. An admitted attempt can still execute after the budget expires.

Replica health is reported through `ConnectionStateChanged` with the replica's endpoint.

### Cluster routing

Cluster replicas come from `CLUSTER SLOTS` and use `READONLY`. Strict `Replica` fails without a usable replica; preferred policies fall back on selection failures and `LOADING`, `MASTERDOWN`, or `CLUSTERDOWN`.

- Writes, unknown commands, transactions, cache-backed reads, and `TOUCH` stay on primaries.
- `MEMORY USAGE`, `EVAL_RO`, and `EVALSHA_RO` run on the selected node; read-only scripts need not be deterministic.
- Batches use replicas only when every operation is an eligible read. Cursors stay on their issuing node.
- Replica refresh budget: `ConnectTimeout + CommandTimeout` (`ConnectTimeout` twice when `CommandTimeout` is disabled). Failed refreshes keep existing routes.

# Respire

**Redis for .NET, minus the ceremony.**

You put plain C# objects in, you get plain C# objects back. And the stuff that's usually a pain
to build on Redis (caching, locks, queues, rate limits) is a single call.

It talks to Redis, Valkey, KeyDB, and anything else that speaks RESP, on .NET 10 and .NET 11.

[Documentation](https://respire.tomlonghurst.dev/) ·
[Quick start](https://respire.tomlonghurst.dev/docs/quick-start) ·
[Performance](https://respire.tomlonghurst.dev/docs/performance) ·
[Coming from StackExchange.Redis?](https://respire.tomlonghurst.dev/docs/stackexchange-redis)

## Getting started

```bash
dotnet add package Respire
```

```csharp
await using var redis = await RespireClient.ConnectAsync("redis://localhost");

await redis.SetAsync("user:1", new User("Ada", 36), expiry: TimeSpan.FromMinutes(5));

User? user = await redis.GetAsync<User>("user:1");
```

Yep, that's it. No multiplexer to configure, no `RedisValue` to unwrap.

A couple of tips:

- Make **one client** when your app starts and share it everywhere. It pipelines concurrent calls
  for you and reconnects by itself if the connection drops.
- On ASP.NET Core? Grab `Respire.DependencyInjection` and call `services.AddRespire(connectionString)`.

## Standout feature: client-side caching

Most of the time, your app reads the same keys over and over. Respire can keep those values in
your app's memory, so a repeat read never leaves the process.

The clever bit is that Redis keeps the cache honest. Respire asks Redis to track the keys it reads
(`CLIENT TRACKING`), and when one of them changes, Redis tells Respire and the entry is dropped.
The next read fetches the fresh value. You don't write any invalidation code, and you use the same
typed API as before.

```csharp
await using var redis = await RespireClient.ConnectAsync(new RespireOptions
{
    Endpoints = { new RespireEndpoint("localhost") },
    ClientSideCache = new(),
});
```

**What it does for performance:** in our benchmarks against a local Redis container, a `GET`
served from the cache took **<!-- benchmark:cache-get-hit -->103 ns<!-- /benchmark -->** with no allocation. The same
read from Redis took <!-- benchmark:cache-get-server -->17.8 μs<!-- /benchmark -->, so a cache hit was roughly
<!-- benchmark:cache-get-speedup -->170<!-- /benchmark --> times faster. Over a real network the gap only gets bigger, and
every hit is one less request for your Redis server to handle.

A few things worth knowing:

- It needs RESP3, so Redis 6 or later (or a compatible server).
- It's bounded out of the box: 10,000 entries, 64 MiB, and a 5-minute local lifetime by default.
  You can change all three, and limit caching to hot key prefixes.
- Writes made through the client evict the keys they touch, and the cache is cleared on reconnect.
- Like any server-assisted cache, it can't hear about changes during a network partition it hasn't
  noticed yet. Keep a finite local lifetime as a safety net.

The [client-side caching guide](https://respire.tomlonghurst.dev/docs/fundamentals/client-side-caching)
covers which commands are cached and how to tune it.

## Why you might like it

- **You get real types back.** `string?`, `long`, `bool`, `TimeSpan`, or your own `T?`. No
  wrapper types to unpack.
- **Hot reads come straight from memory.** Client-side caching, kept fresh by Redis itself (see
  above).
- **Pipelining just happens.** Calls made at the same time share socket writes. There's no
  batching switch to remember.
- **Blocking commands don't block everyone else.** `BLPOP` and blocking stream reads get their
  own connections, so the rest of your app keeps moving.
- **Batteries included.** Locks, rate limiters, semaphores, leader election, job queues, and
  stream workers are all here. No extra libraries to glue together.
- **It copes when things go wrong.** Automatic reconnects, Cluster and Sentinel failover, safe
  retries, circuit breakers, and timeout errors that actually tell you what was going on.
- **Tests without Docker.** There's an in-memory server with a fake clock that runs your real
  client code.
- **Every command is covered.** Typed APIs per data type (`redis.Hashes`, `redis.Streams`, …),
  typed JSON, Search, TimeSeries, and vectors. And if you need something unusual, you can send any
  raw command.

## The tricky stuff, one call each

Here's a quick tour of things that normally take a fair bit of code.

### Caching that won't stampede your database

Respire checks memory first, then Redis, and only then calls your loader. If lots of requests
miss at the same time, they share a single loader call.

```csharp
await using var redis = await RespireClient.ConnectAsync(new RespireOptions
{
    Endpoints = { new RespireEndpoint("localhost") },
    ClientSideCache = new() { CoalesceConcurrentMisses = true },
});

User? user = await redis.GetOrSetAsync<User>("user:42", LoadUserAsync, TimeSpan.FromMinutes(5));

static ValueTask<User?> LoadUserAsync(CancellationToken cancellationToken) => new(new User("Ada", 36));
```

### A distributed lock that keeps itself alive

The lock renews itself while your work runs, and it's released when you dispose it.

```csharp
await using var attempt = await redis.Locks.AcquireAsync(
    "locks:nightly-report", TimeSpan.FromSeconds(30), keepAlive: true);

if (attempt.Acquired)
{
    await RunReportAsync(attempt.Lock.KeepAliveCancellationToken);
}
```

### One rate limit across all your servers

It's a standard .NET `RateLimiter`, so you can plug it straight into ASP.NET Core's rate
limiting middleware.

```csharp
using Respire.Coordination;

await using var limiter = redis.Coordination.RateLimiters.SlidingWindow(
    $"limits:api:{userId}", permitLimit: 100, window: TimeSpan.FromMinutes(1), segments: 6);

using var lease = await limiter.AcquireAsync(1, cancellationToken);
if (!lease.IsAcquired)
{
    return; // Over the limit: reject the request, for example with HTTP 429.
}
```

### Transactions that retry for you

Read a value, decide what to do, write the result. If someone else changes the key in the
meantime, Respire simply runs your callback again.

```csharp
await redis.RunTransactionWithReadsAsync(["stock:42"], async (reads, transaction, token) =>
{
    long stock = long.Parse(await reads.GetStringAsync("stock:42", token) ?? "0");
    if (stock > 0)
        transaction.Set("stock:42", stock - 1);
});
```

### A queue that doesn't lose messages

Duplicate sends are ignored, and if a worker dies mid-job, the message comes back for someone
else to pick up.

```csharp
using System.Text;
using Respire.Streaming;

var queue = new RespireReliableQueue<string>(redis, "emails", Encoding.UTF8.GetBytes, Encoding.UTF8.GetString);
await queue.SendAsync("welcome:ada@example.com", deduplicationId: "welcome:42");

foreach (var message in await queue.ReceiveAsync(visibilityTimeout: TimeSpan.FromSeconds(30)))
{
    await HandleAsync(message.Payload);
    await queue.AckAsync(message);
}
```

### Pub/sub is just a loop

Subscribe, then `await foreach` over the messages.

```csharp
await using var orders = await redis.SubscribeAsync("orders");

await foreach (var message in orders)
{
    Console.WriteLine(message.Text);
}
```

### Lots of commands, one round trip

Queue up a batch, send it once, and read back typed results.

```csharp
await using var batch = redis.CreateBatch();
var name = batch.GetString("name");
var visits = batch.Increment("visits");
await batch.ExecuteAsync();

Console.WriteLine($"{name.Result}: {visits.Result}");
```

### Tests that don't need Docker (or patience)

Want to check a key expires after 20 minutes? Move the fake clock forward instead of waiting.

```csharp
using Respire.Testing;

var clock = new RespireFakeClock();
await using var server = new RespireFakeServer(clock);
await using var client = await RespireClient.ConnectAsync(server.CreateOptions());

await client.SetAsync("session", "abc", expiry: TimeSpan.FromMinutes(20));
clock.Advance(TimeSpan.FromMinutes(21));
string? expired = await client.GetStringAsync("session"); // null
```

## What else is in there?

Quite a lot. Here are the highlights:

| If you want… | With Respire |
| --- | --- |
| [ASP.NET Core registration](https://respire.tomlonghurst.dev/docs/integrations/dependency-injection) | `services.AddRespire(connectionString)` |
| [`IDistributedCache` and `HybridCache`](https://respire.tomlonghurst.dev/docs/integrations/caching) | `services.AddRespireHybridCache(...)` |
| [.NET Aspire](https://respire.tomlonghurst.dev/docs/integrations/aspire) (coming to NuGet soon) | `builder.AddRespireClient("cache")` |
| [Stream consumer workers](https://respire.tomlonghurst.dev/docs/guides/stream-workers) | `services.AddRespireStreamWorker<THandler>(stream, group)` |
| [Job queues with retries and scheduling](https://respire.tomlonghurst.dev/docs/guides/job-queues) | `services.AddRespireJobQueue<THandler, TJob>(...)` |
| [Leader election with fencing tokens](https://respire.tomlonghurst.dev/docs/guides/coordination) | `new RespireLeaderElection(...)` |
| [Semaphores, read-write locks, latches, Redlock](https://respire.tomlonghurst.dev/docs/guides/coordination) | `redis.Coordination.CreateSemaphore(key, capacity)` |
| [A blocking work queue](https://respire.tomlonghurst.dev/docs/guides/blocking-queues) | `redis.Lists.LeftPopAsync(key, waitFor: timeout)` |
| [Cluster and Sentinel](https://respire.tomlonghurst.dev/docs/fundamentals/connections) | `?cluster=true` for Cluster, `?serviceName=mymaster` for Sentinel |
| [OpenTelemetry](https://respire.tomlonghurst.dev/docs/integrations/observability) | Traces and metrics built in |
| [NativeAOT](https://respire.tomlonghurst.dev/docs/fundamentals/values-and-serialization#nativeaot-and-trimming) | Pass a source-generated `JsonSerializerContext` |

## Which package do I need?

Start with `Respire`. Add the others when you need what they bring.

| Package | What you get |
| --- | --- |
| `Respire` | The client, locks, pub/sub, streams, batches, Cluster, and Sentinel |
| `Respire.Coordination` | Rate limiters, semaphores, read-write locks, latches, leader election, and Redlock |
| `Respire.Streaming` | Reliable queues, job queues, and stream workers |
| `Respire.DependencyInjection` | `AddRespire` and keyed clients |
| `Respire.Caching`, `Respire.Caching.Hybrid` | `IDistributedCache` and `HybridCache` |
| `Respire.Json`, `.Search`, `.TimeSeries`, `.Probabilistic` | Typed module APIs such as `redis.Json` |
| `Respire.Testing`, `Respire.Testing.Containers` | An in-memory server, or Redis in a container |

There are also packages for SignalR, DataProtection, output caching, health checks,
FusionCache, and more. The [package guide](https://respire.tomlonghurst.dev/docs/packages) has
the full list.

## Versioning

**2.0.0** is the first stable release. From here on, breaking a supported API means a new major
version. The details are in [versioning and compatibility](https://respire.tomlonghurst.dev/docs/versioning).

## Contributing

Found a bug or have an idea? Issues and pull requests are very welcome. Have a look at
[CONTRIBUTING.md](CONTRIBUTING.md) to get started.

## License

[MIT](https://github.com/thomhurst/Respire/blob/main/LICENSE)

---
title: Performance
description: How Respire compares with StackExchange.Redis, and how to tune it for your workload.
---

import benchmarks from '@site/src/data/benchmark-headlines.json';

# Performance

Respire is built for high-concurrency workloads with low allocation. Concurrent callers share
socket writes automatically, and most commands allocate little or nothing per call.

## Results against StackExchange.Redis

These figures come from the latest published BenchmarkDotNet results on {benchmarks.runtime} against
StackExchange.Redis {benchmarks.environment.stackExchangeRedis}, on a Linux runner with {benchmarks.environment.runner}
talking to a local Redis {benchmarks.environment.redis} container. Each comparison ran both clients on the
same machine. For the full, weekly-refreshed tables, see [Benchmarks](./benchmarks). For sustained load with
many concurrent callers, see [Stress tests](./stress-tests).

**Concurrent and pipelined reads.** Mean time per GET, and the throughput it equals, when many GETs
are in flight at once:

| Workload | Respire | StackExchange.Redis |
| --- | --- | --- |
| 200 pipelined GETs | {benchmarks.pipelinedGet.respire} (about {benchmarks.pipelinedGet.respirePerSecond} GET/s) | {benchmarks.pipelinedGet.stackExchange} (about {benchmarks.pipelinedGet.stackExchangePerSecond} GET/s) |
| 50 concurrent GETs | {benchmarks.concurrentGet.respire} (about {benchmarks.concurrentGet.respirePerSecond} GET/s) | {benchmarks.concurrentGet.stackExchange} (about {benchmarks.concurrentGet.stackExchangePerSecond} GET/s) |

**Single commands.** One awaited command at a time is dominated by the network round trip and
Redis itself. Across the {benchmarks.sequential.operations} measured sequential operations, Respire took {benchmarks.sequential.difference} on
average than StackExchange.Redis. In runs of 100 sequential commands, GET took {benchmarks.sequentialGet.respire} against {benchmarks.sequentialGet.stackExchange},
and SET took {benchmarks.sequentialSet.respire} against {benchmarks.sequentialSet.stackExchange}.

**Allocations.** In the same GET runs, Respire allocated {benchmarks.sequentialGet.respireAllocated} per command against {benchmarks.sequentialGet.stackExchangeAllocated}.
Respire allocated nothing for {benchmarks.zeroAllocation.commands}, where StackExchange.Redis allocated {benchmarks.zeroAllocation.stackExchangeAllocated} per command.

**Client-side cache hits.** With [client-side caching](./fundamentals/client-side-caching), a
repeated read is served from local memory instead of a server round trip. A Respire GET cache
hit took {benchmarks.cacheGet.hit}, against {benchmarks.cacheGet.server} for a Respire server read and {benchmarks.cacheGet.stackExchange} for a StackExchange.Redis
server read with its client-side cache off. The [benchmarks page](./benchmarks) also compares
both clients' cache hits.

**Pub/sub.** Publishing a message and consuming it with a single subscriber took {benchmarks.pubSub.respire} against
{benchmarks.pubSub.stackExchange}, and allocated {benchmarks.pubSub.respireAllocated} against {benchmarks.pubSub.stackExchangeAllocated}.

:::note
These are local-container measurements, not Cluster, Sentinel, TLS or remote-network results.
Results move by several percent between runs and machines, so compare clients within one run.
:::

## Automatic pipelining

Concurrent calls share socket writes automatically. No batching mode is needed:

```csharp
await Task.WhenAll(
    redis.GetStringAsync("a").AsTask(),
    redis.GetStringAsync("b").AsTask(),
    redis.IncrementAsync("hits").AsTask());
```

The more work you have in flight, the more Respire can combine into each write. Issue
independent commands concurrently instead of awaiting them one by one.

## Connection count tuning

The default is one multiplexed connection, which usually gives the best throughput. If
profiling shows large concurrent responses saturating one socket, benchmark two:

```csharp
var redis = await RespireClient.ConnectAsync(new RespireOptions
{
    Endpoints = { new RespireEndpoint("localhost", 6379) },
    Connections = 2,
});
```

More connections split commands into smaller batches and add overhead. Raise this only when
measurements show one connection is the bottleneck.

## When explicit batches help

Use `CreateBatch` to queue commands one by one and send them in one flush. This helps when
you build a group of commands in a loop and want them to leave together. See
[batches and transactions](./guides/batches-and-transactions).

## Buffer ownership

Normal APIs return managed strings or arrays. For large payloads on measured hot paths,
[leased reads](./fundamentals/values-and-serialization#zero-copy-leased-reads) return pooled
memory that you must dispose.

## Dedicated blocking pool

`BLPOP`, `BLMOVE`, and blocking stream reads use a dedicated connection pool, so they do not
delay other commands.

## ReadyToRun publishing

Publishing with `PublishReadyToRun` compiles every assembly ahead of time to shorten startup.
Respire compiles a specialized send path for each command shape, so that most commands allocate
little or nothing. A ReadyToRun image contains all of those paths, including the ones your
application never calls, so `Respire.dll` grows to roughly ten times its normal size, from about
4 MB to about 40 MB for `linux-x64` on .NET 11. The size varies by platform and .NET version.

If image size matters more than startup time, leave Respire out of ReadyToRun compilation:

```xml
<ItemGroup>
  <PublishReadyToRunExclude Include="Respire.dll" />
</ItemGroup>
```

The JIT then compiles only the paths your application uses, the first time each one runs.

## Measure your workload

Published numbers are a starting point. Your payload sizes, concurrency, serializer, server and
network matter more, so profile your own workload before tuning.

The repository's [`benchmarks`](https://github.com/thomhurst/Respire/tree/main/benchmarks)
folder contains the suites behind these results. `benchmarks/Respire.Benchmarks` covers protocol,
pipeline, throughput and allocation scenarios:

```bash
bash ./run-benchmarks.sh -t All
```

The StackExchange.Redis comparison lives in `benchmarks/Respire.ComparisonBenchmarks`. It uses
`REDIS_HOST`/`REDIS_PORT` when set, otherwise it starts a throwaway Redis container:

```bash
dotnet run -c Release -f net11.0 --project benchmarks/Respire.ComparisonBenchmarks -- --filter '*'
```

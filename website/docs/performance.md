---
title: Performance
description: How Respire compares with StackExchange.Redis, and how to tune it for your workload.
---

import benchmarks from '@site/src/data/benchmark-headlines.json';

# Performance

Respire is built for high-concurrency workloads with low allocation. Concurrent callers share
socket writes automatically, and most commands allocate little or nothing per call.

## Results against StackExchange.Redis

These figures come from one BenchmarkDotNet run on .NET 11 against StackExchange.Redis 3.5.0,
on a 4-vCPU (2 physical cores, AMD EPYC 9V74) GitHub-hosted Linux runner talking to a local
Redis 8.12 container. Both clients ran on the same machine in that run. For the full,
weekly-refreshed tables, see [Benchmarks](./benchmarks). For sustained load with many concurrent callers, see
[Stress tests](./stress-tests).

**Concurrent and pipelined reads.** When many GETs are in flight at once, Respire completes
them faster:

| Workload | Respire | StackExchange.Redis |
| --- | --- | --- |
| 200 pipelined GETs | 1.36 μs per GET (about 735,000 GET/s) | 1.60 μs per GET (about 627,000 GET/s) |
| 50 concurrent GETs | 3.12 μs per GET | 3.27 μs per GET |

The 50 concurrent GET difference is within measurement noise.

**Single commands.** One awaited command at a time is dominated by the network round trip and
Redis itself. Respire was about 6–12% faster across the 17 measured sequential operations,
for example 82.9 vs 90.3 μs for GET and 83.1 vs 89.6 μs for SET, measured as 100 sequential
commands per iteration.

**Allocations.** Respire allocates far less per command. In the same run, GET allocated 49 B
against 337 B; EXISTS, INCR, PING, SADD, HSET and SET allocated 0 B against roughly 230–265 B.

**Client-side cache hits.** With [client-side caching](./fundamentals/client-side-caching), a
repeated read is served from local memory instead of a server round trip. A Respire GET cache
hit took {benchmarks.cacheGet.hit}, against {benchmarks.cacheGet.server} for a Respire server read and {benchmarks.cacheGet.stackExchange} for a StackExchange.Redis
server read with its client-side cache off. The [benchmarks page](./benchmarks) also compares
both clients' cache hits.

**Pub/sub.** Publish-to-consume latency for a single subscriber is on par (114.0 vs 114.8 μs),
with lower allocation (336 B vs 608 B).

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

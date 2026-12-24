---
title: Probabilistic data structures
---

`Respire.Probabilistic` adds typed commands for Redis Bloom filters, Cuckoo filters, Count-Min Sketches, Top-K sketches and t-digest sketches. These types are built into Redis Open Source 8+; older deployments need Redis Stack or the RedisBloom module.

```bash
dotnet add package Respire.Probabilistic
```

With C# 14 or later, import `Respire.Probabilistic` and use `client.Probabilistic` on `RespireClient` or `IRespireClient`. It returns one wrapper per client (a `WithKeyPrefix` view gets its own, keeping its prefix), does no network I/O, and never disposes the client. On earlier C# versions, use `new RespireProbabilisticClient(client)`.

```csharp
using Respire;
using Respire.Probabilistic;

await using var client = await RespireClient.ConnectAsync("localhost:6379");
var probabilistic = client.Probabilistic;

await probabilistic.BloomReserveAsync("seen:users", errorRate: 0.01, capacity: 100_000);
await probabilistic.BloomAddAsync("seen:users", "user:42");
var maybeSeen = await probabilistic.BloomExistsAsync("seen:users", "user:42");

await probabilistic.CountMinInitializeByProbabilityAsync("events:counts", 0.001, 0.01);
await probabilistic.CountMinIncrementAsync("events:counts", new Dictionary<RespireValue, long>
{
    ["page:view"] = 1,
    ["purchase"] = 1,
});
var counts = await probabilistic.CountMinQueryAsync("events:counts", ["page:view", "purchase"]);

await probabilistic.TDigestCreateAsync("latency:api");
await probabilistic.TDigestAddAsync("latency:api", [12.4, 19.1, 35.8]);
var percentiles = await probabilistic.TDigestQuantileAsync("latency:api", [0.5, 0.95, 0.99]);
```

| Type | Operations |
| --- | --- |
| Bloom | Reserve, add, exists, multi-add, multi-exists, insert (capacity and error rate set independently), cardinality, info, incremental dump/load |
| Cuckoo | Reserve, add/add-if-absent, insert/insert-if-absent, delete, exists, multi-exists, count, info, incremental dump/load |
| Count-Min | Initialize by dimensions or probability, batched increment and query, info, merge with integer weights |
| Top-K | Reserve options, add, weighted increment, query, count, list (optionally with counts), info |
| t-digest | Create/reset, merge options, add, min/max, quantile, CDF, rank/reverse rank, by-rank/by-reverse-rank, trimmed mean, info |

- `BloomInsertAsync` and `BloomMultiAddAsync` throw `RespireBloomBatchException` when Redis returns an error for an individual item. Earlier writes can already have taken effect. `ItemResults` lists the replies in input order. `true` means inserted, `false` means the filter reported the item as already present, and `null` means Redis rejected that item. `ItemErrors` gives the Redis error text by zero-based input index. `SkippedCount` counts the inputs at the end of the batch that Redis did not process.
- Cuckoo insert and insert-if-absent return a `RespireCuckooInsertResult` per item (`Inserted`, `AlreadyExists` or `FilterFull`), so a full filter is not reported as success.
- Bloom and Cuckoo `Expansion` accepts 0 to 32768. With `Expansion = 0`, the filter does not grow when it is full.
- Count-Min and Top-K increment batches accept zero deltas. Each zero delta is sent to Redis with its item.
- `CountMinIncrementAsync` accepts negative deltas, which lower an estimate. They need Redis 8.12 or later; earlier versions reject them. A delta that would take an estimate below zero throws `RespireServerException`, but Redis can already have applied the other deltas in the batch.
- Count-Min merge weights can be zero, which ignores that source, or negative, which subtracts it. Redis rejects a merge that would make a count negative.
- `TopKIncrementAsync` accepts deltas from 0 to 100,000. A delta outside this range rejects the whole batch before sending it to Redis. Top-K add and increment return evicted items as nullable byte arrays, preserving binary items.
- t-digest CDF, rank, and reverse-rank queries accept `double.NegativeInfinity` and `double.PositiveInfinity` as probes for the distribution bounds. Observations added to a t-digest must be finite.
- Keys receive the `WithKeyPrefix` prefix. Multi-key merges route by destination and source keys and enforce Cluster slot rules.
- Mutations, including merges, invalidate only the written key (the merge destination) in the client-side cache.

## Command hooks

With a concrete `RespireClient`, [logical command hooks](command-hooks.md#typed-modules)
cover each typed operation from admission before argument preparation through final result
conversion and owned cleanup. Rejection sends no command; conversion failures report `Failed`
instead of success for the raw reply. Hook names are the Redis command names, such as `BF.ADD`,
`CMS.MERGE` and `TDIGEST.QUANTILE`. Both merge overloads complete one owner.

The five Info methods and `TopKListAsync` return raw results: completion occurs at transfer,
and the caller must dispose the result after reading it. An external `IRespireClient`
decorator retains its own public execution boundary. Nested commands started by application
code or hook callbacks remain independently observed.

# Respire vs Valkey GLIDE benchmarks

`GlideCommonOperationsBenchmarks` compares Respire with the
[Valkey GLIDE](https://github.com/valkey-io/valkey-glide-csharp) C# client
(`Valkey.Glide` package) across common commands: PING, GET (string and long),
SET with 13 B, 1 KB and 10 KB values, 100 sequential GETs and SETs, INCR,
EXISTS, HSET, HGET, LPUSH+LPOP, SADD, SISMEMBER, 50 concurrent GETs, 200
auto-pipelined GETs (individually issued, overlapping calls) and 200 GETs in an
explicit non-atomic batch (GLIDE `Batch` with `Exec`, Respire
`RespireClient.CreateBatch()`). Valkey GLIDE is the baseline in each group, so a
Ratio below 1.00 means Respire is faster.

Both clients use their default configuration, with RESP3 set explicitly on
Respire to match GLIDE. GLIDE uses its native `GlideClient` API (one multiplexed
connection, RESP3, Rust core over FFI). Each BenchmarkDotNet process connects
only the client it measures, so GLIDE's Rust runtime never runs alongside a
Respire measurement, and vice versa.

Both decode string replies to `string`. Methods that decode a single reply await
it inside the same `async ValueTask` wrapper on both clients. GLIDE's SET returns
no result, so its SET cases return `Task`. Setup checks that the measured client
reads the seeded values, including through its batch, before it measures
anything.

## Run on GitHub Actions

The `benchmark-valkey-glide.yml` workflow runs on `ubicloud-standard-8` (8 vCPUs /
4 physical AMD EPYC cores) with .NET 11 and a `valkey/valkey:9.0` container on
`127.0.0.1:6379` (`--network host`, persistence disabled, pinned to a dedicated
physical core while the client runs on the remaining cores). Start it in one of
two ways:

```sh
# Measure a pull request head (default job)
gh pr edit <number> --add-label run-valkey-glide-benchmarks

# Manual run with a chosen filter and job preset
gh workflow run benchmark-valkey-glide.yml -f job=default -f filter='*'
```

To measure a later push, remove the label and add it again. Results go to the
job summary. The `valkey-glide-benchmarks-net11.0` artifact holds the
BenchmarkDotNet reports, `project.assets.json` with resolved dependency
versions, and `rig.txt` with the commit, runner, CPU and server identity.

## Run locally

Without `REDIS_HOST`, setup uses Testcontainers to start a throwaway Valkey 9.0
container from a pinned image digest, with persistence disabled, so Docker must
be running:

```sh
dotnet run -c Release -f net11.0 --project benchmarks/Respire.GlideComparisonBenchmarks -- --filter '*' --job short
```

Set `REDIS_HOST` and `REDIS_PORT` to use an existing server instead. Use an
isolated server: the suite writes `bench:*` and `seeded:*` keys.

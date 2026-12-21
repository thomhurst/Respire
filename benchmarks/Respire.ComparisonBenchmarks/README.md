# Client comparison benchmarks

The `benchmark-comparison.yml` workflow runs on `ubicloud-standard-8` (8 vCPUs /
4 physical AMD EPYC cores) with .NET 11 and a pinned Redis 8.12 container on
`127.0.0.1:6379` (`--network host`, persistence disabled, pinned to a dedicated
physical core while the client runs on the remaining cores). The suite measures
the StackExchange.Redis version pinned in this directory's
`Directory.Packages.props` by default; the libraries keep the stable 3.x version from the
repository's central `Directory.Packages.props`. The weekly run uses the suite's
version and BenchmarkDotNet's `default` job. Manual runs can select the
repository's 3.x version instead:

```sh
gh workflow run benchmark-comparison.yml -f job=default -f filter='*'
gh workflow run benchmark-comparison.yml -f stackexchange-version=repository -f job=default -f filter='*'
```

Use `--ref <branch>` to measure benchmark changes before merging. Start runs and
return to their artifacts later; the issue/PR loop must not wait for them.
Use `job=dry` with a focused filter to validate setup without producing meaningful
measurements. Runs on the `repository` version and dry runs never overwrite the
weekly docs page.

Each artifact includes BenchmarkDotNet reports, `project.assets.json` with resolved
dependency versions, and `rig.txt` with the commit, run URL, resolved
StackExchange.Redis version, runner image, CPU, OS, .NET SDK/runtime and Redis image
identity. Artifact names for the `repository` version end in `-seredis-repository`.
Compare Respire with StackExchange.Redis measured in the same job; separate hosted
runners need not have identical hardware.

Runs default to a single dedicated runner (`runs`, default `1`) to keep paid
runner time short; manual dispatches can select `runs=3` or `runs=5` across
separate runners when multi-run verification is needed (artifact names carry
`-round-<n>`, and multi-run docs chart the median Respire / StackExchange.Redis
ratio).

Both clients use RESP3. StackExchange.Redis defaults to RESP2, so every suite sets
RESP3 on both clients explicitly, and setup fails unless `CLIENT INFO` reports
`resp=3` for each measured connection. Each BenchmarkDotNet process connects only
the client it measures (`[GlobalSetup(Targets = ...)]`), so the other client's
heartbeat timers and socket threads never run alongside a measurement. Setup reads
the seeded values back through each measured decoding path before timing starts.

Both clients decode string replies to `string`. Methods that decode a single reply
await it inside the same `async ValueTask` wrapper on both clients, so neither pays
a benchmark-only state machine the other avoids; the wrapper allocates only when
the operation completes asynchronously. The `x100 sequential` categories amortize
it across 100 operations.

| Suite | Measurement |
| --- | --- |
| `CommonOperationsBenchmarks` | Single operations, 1/10 KB writes, 100 sequential operations, 50 concurrent GETs, 200 auto-pipelined GETs (individually issued, overlapping calls) and 200 GETs in an explicit batch (`IDatabase.CreateBatch()` and `RespireClient.CreateBatch()`). StackExchange uses the established `IDatabase` Task API as the baseline; on 4.0, `GET` and `GET x100 sequential` also measure its `Strings.GetAsync` ValueTask API. |
| `PubSubComparisonBenchmarks` | One publish through consumption of its message by one subscriber, including UTF-8 string decoding; both clients use separate command/subscription connections. |
| `ClientSideCachingBenchmarks` | Respire local hits and both clients' uncached server reads. StackExchange caching is deliberately disabled here. |
| `ClientCacheComparisonBenchmarks` | 4.0 only (not built for 3.x): both clients' local GET hits, for existing and missing keys. StackExchange uses `Strings.GetAsync` (ValueTask); both return strings. |

The 4.0 cache comparison uses RESP3 broadcast tracking (named explicitly on
StackExchange.Redis, whose prefixes otherwise select per-client tracking), isolated
prefixes, 64 MiB / 10,000-entry bounds and one-day local lifetimes so expiry does not
interrupt steady hits. Setup warms the default admission policy and checks Redis GET
counters with an uncached positive control on a short-lived connection from the same
library, then verifies that repeated reads on both clients produce the expected value
without reaching Redis. Use an isolated Redis instance:
other GET traffic makes that check fail. These cases measure hot hits, not cache
admission, invalidation or expiration cost.

To measure another version locally, set `STACKEXCHANGE_REDIS_BENCHMARK_VERSION` to a
package version, or to `repository` for the central 3.x dependency, before **both**
building and running. It is inherited by BenchmarkDotNet's generated builds. The
override lives in this benchmark directory and does not upgrade library packages.
Omit the variable (or set `default`) to use the version the suite pins.

```sh
dotnet build benchmarks/Respire.ComparisonBenchmarks -c Release -f net11.0
dotnet run --project benchmarks/Respire.ComparisonBenchmarks -c Release -f net11.0 --no-build -- \
  --filter '*ClientCacheComparisonBenchmarks.*' '*PubSubComparisonBenchmarks.*' --job Dry
```

`REDIS_HOST` and `REDIS_PORT` select an existing isolated server; without them,
each benchmark case owns a throwaway Testcontainer running the same pinned Redis
8.12 image as CI, with persistence disabled. Agents must invoke local .NET
commands through `scripts/Invoke-AgentDotNet.ps1` and leave full measurement runs
to CI. Dry runs are correctness checks, not publishable performance results.

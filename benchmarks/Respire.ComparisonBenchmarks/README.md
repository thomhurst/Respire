# Client comparison benchmarks

The `benchmark-comparison.yml` workflow runs on `ubicloud-standard-8` (8 vCPUs /
4 physical AMD EPYC cores) with .NET 11 and a pinned Redis 8.12 container on
`127.0.0.1:6379` (`--network host`, persistence disabled, pinned to a dedicated
physical core while the client runs on the remaining cores). The weekly run uses
the repository's StackExchange.Redis version and BenchmarkDotNet's `default` job.
Manual runs can select pinned `3.4.5` or `4.0.127-alpha` baselines:

```sh
gh workflow run benchmark-comparison.yml -f stackexchange-version=3.4.5 -f job=default -f filter='*'
gh workflow run benchmark-comparison.yml -f stackexchange-version=4.0.127-alpha -f job=default -f filter='*'
```

Use `--ref <branch>` to measure benchmark changes before merging. Start runs and
return to their artifacts later; the issue/PR loop must not wait for them.
Use `job=dry` with a focused filter to validate setup without producing meaningful
measurements. Custom-version and dry runs never overwrite the weekly docs page.

Each artifact includes BenchmarkDotNet reports, `project.assets.json` with resolved
dependency versions, and `rig.txt` with the commit, run URL, runner image, CPU, OS,
.NET SDK/runtime and Redis image identity. Custom-version artifact names include
the selected version. Compare Respire with StackExchange.Redis measured in the
same job; separate hosted runners need not have identical hardware.

Runs default to a single dedicated runner (`runs`, default `1`) to keep paid
runner time short; manual dispatches can select `runs=3` or `runs=5` across
separate runners when multi-run verification is needed (artifact names carry
`-round-<n>`, and multi-run docs chart the median Respire / StackExchange.Redis
ratio).

| Suite | Measurement |
| --- | --- |
| `CommonOperationsBenchmarks` | Single operations, 1/10 KB writes, 50 concurrent GETs and 200 pipelined GETs; StackExchange uses the established `IDatabase` Task API in both versions. |
| `PubSubComparisonBenchmarks` | One publish through consumption of its message by one subscriber, including UTF-8 string decoding; both clients use RESP3 with separate command/subscription connections. |
| `ClientSideCachingBenchmarks` | Respire local hits and both clients' uncached server reads. StackExchange caching is deliberately disabled here, including on 4.0. |
| `ClientCacheComparisonBenchmarks` | 4.0 only: both clients' local GET hits, for existing and missing keys. StackExchange uses `Strings.GetAsync` (ValueTask); both return strings. |

The 4.0 cache comparison uses RESP3 broadcast tracking, isolated prefixes, 64 MiB /
10,000-entry bounds and one-day local lifetimes so expiry does not interrupt steady
hits. Setup warms the default admission policy and checks Redis GET counters with
an uncached positive control, then verifies that repeated reads on both clients
produce the expected value without reaching Redis. Use an isolated Redis instance:
other GET traffic makes that check fail. These cases measure hot hits, not cache
admission, invalidation or expiration cost.

For local validation, set `STACKEXCHANGE_REDIS_BENCHMARK_VERSION` before **both**
building and running. It is inherited by BenchmarkDotNet's generated builds. The
override lives in this benchmark directory and does not upgrade library packages.
Omit the variable (or set `repository`) to use the normal central dependency.

```sh
export STACKEXCHANGE_REDIS_BENCHMARK_VERSION=4.0.127-alpha
dotnet build benchmarks/Respire.ComparisonBenchmarks -c Release -f net11.0
dotnet run --project benchmarks/Respire.ComparisonBenchmarks -c Release -f net11.0 --no-build -- \
  --filter '*ClientCacheComparisonBenchmarks.*' '*PubSubComparisonBenchmarks.*' --job Dry
```

`REDIS_HOST` and `REDIS_PORT` select an existing isolated server; without them,
each benchmark case owns a throwaway Testcontainer. Agents must invoke local .NET
commands through `scripts/Invoke-AgentDotNet.ps1` and leave full measurement runs
to CI. Dry runs are correctness checks, not publishable performance results.

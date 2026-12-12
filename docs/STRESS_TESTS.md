---
title: Stress tests
description: Latest sustained Respire and StackExchange.Redis stress-test results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Stress tests

:::info Automated results
Generated 2026-12-12 11:08 UTC from commit `f8a953046d03`. See the [GitHub Actions run](https://github.com/thomhurst/Respire/actions/runs/48965339769) for logs, JSON results, and downloadable artifacts.
:::

1 min measured (+10s warmup) per scenario/client pass, 50 concurrent workers, 1,024 B values, .NET 11.0.1, Ubuntu 24.04.5 LTS.

## Throughput

<ComparisonBarChart
  title="Sustained throughput"
  description="Operations per second. Longer bars are better."
  format="integer"
  data={[{"label":"ping","other":546252,"respire":845681},{"label":"get","other":279946,"respire":649762},{"label":"set","other":430188,"respire":724560},{"label":"incr","other":518034,"respire":758213},{"label":"hash","other":169114,"respire":336621},{"label":"list","other":169595,"respire":290990},{"label":"mixed","other":318495,"respire":647358}]}
/>
| Scenario | StackExchange.Redis ops/s | Respire ops/s | Respire / StackExchange |
|---|---:|---:|---:|
| ping | 546,252 | 845,681 | 1.55x |
| get | 279,946 | 649,762 | 2.32x |
| set | 430,188 | 724,560 | 1.68x |
| incr | 518,034 | 758,213 | 1.46x |
| hash | 169,114 | 336,621 | 1.99x |
| list | 169,595 | 290,990 | 1.72x |
| mixed | 318,495 | 647,358 | 2.03x |

A ratio above 1.00x means Respire sustained more operations per second.

## Details

| Scenario | Client | Ops/s | p50 ms | p95 ms | p99 ms | p99.9 ms | Max ms | Errors | Alloc/op | Gen0/1/2 | GC pause s | CPU µs/op | Drift % | Status |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| ping | StackExchange.Redis | 546,252 | 0.058 | 0.291 | 0.465 | 0.610 | 5.3 | 0 | 508 B | 436/144/1 | 0.67 | 5.9 | +0.8 | OK |
| ping | Respire | 845,681 | 0.049 | 0.110 | 0.274 | 0.471 | 5.1 | 0 | 184 B | 3578/1/0 | 0.70 | 4.2 | +1.1 | OK |
| get | Respire | 649,762 | 0.066 | 0.129 | 0.266 | 0.492 | 6.8 | 0 | 2.26 KB | 10621/1/0 | 1.50 | 5.4 | -3.2 | OK |
| get | StackExchange.Redis | 279,946 | 0.148 | 0.391 | 0.557 | 0.733 | 6.1 | 0 | 3.62 KB | 5186/1345/4 | 1.17 | 13.3 | -0.8 | OK |
| set | StackExchange.Redis | 430,188 | 0.085 | 0.293 | 0.510 | 0.688 | 5.8 | 0 | 518 B | 320/111/4 | 0.52 | 8.3 | +0.8 | OK |
| set | Respire | 724,560 | 0.065 | 0.112 | 0.154 | 0.383 | 1.4 | 0 | 184 B | 3107/1/0 | 0.64 | 5.3 | +3.7 | OK |
| incr | Respire | 758,213 | 0.058 | 0.115 | 0.215 | 0.432 | 2.3 | 0 | 240 B | 4188/1/0 | 0.86 | 4.8 | -3.6 | OK |
| incr | StackExchange.Redis | 518,034 | 0.071 | 0.232 | 0.455 | 0.614 | 7.2 | 0 | 557 B | 413/137/1 | 0.67 | 6.9 | -0.4 | OK |
| hash | StackExchange.Redis | 169,114 | 0.259 | 0.606 | 0.803 | 1.049 | 6.5 | 0 | 3.98 KB | 5198/1729/1 | 1.74 | 21.2 | -0.4 | OK |
| hash | Respire | 336,621 | 0.138 | 0.212 | 0.367 | 0.573 | 5.7 | 0 | 2.34 KB | 7593/1/0 | 1.22 | 11.0 | +2.3 | OK |
| list | Respire | 290,990 | 0.162 | 0.237 | 0.408 | 0.569 | 5.7 | 0 | 2.33 KB | 6123/0/0 | 1.10 | 13.1 | +2.4 | OK |
| list | StackExchange.Redis | 169,595 | 0.264 | 0.590 | 0.770 | 0.971 | 6.0 | 0 | 3.95 KB | 4080/1303/1 | 1.05 | 21.4 | -2.8 | OK |
| mixed | StackExchange.Redis | 318,495 | 0.121 | 0.358 | 0.557 | 0.741 | 5.8 | 0 | 2.71 KB | 4739/1233/2 | 1.32 | 11.3 | +4.8 | OK |
| mixed | Respire | 647,358 | 0.071 | 0.116 | 0.234 | 0.403 | 5.5 | 0 | 1.66 KB | 8645/1/0 | 1.16 | 5.7 | -0.1 | OK |

## Environment

| | |
|---|---|
| CPU | AMD Ryzen 9 7950X3D 16-Core Processor |
| Cores | 6 logical available to the client, 4 physical on the machine |
| GC | Server |
| Redis | 8.12.2 (`mirror.gcr.io/library/redis:8.12@sha256:e490f9a6ba3361161b216cfd6f2fc4126c6e41d63b4c3611fb36dd3f14757030`) |
| Respire | 1.0.0 |
| StackExchange.Redis | 3.5.0 |
| StackExchange.Redis protocol | RESP3 |
| Respire protocol | RESP3 |

## Notes

- Latency is per operation as issued by the workload; composite scenarios (hash, list) time the pair as one operation.
- Both clients are called through identical `async` adapter methods, and the latency and throughput counters are per worker, so Alloc/op and CPU µs/op include a harness overhead that is the same for both clients.
- Each pass runs after a full blocking garbage collection, deletes its keys afterwards, and the client that runs first alternates from one scenario to the next.
- Drift compares the last-third average of per-second throughput samples against the first third; a sustained negative value indicates degradation over the run.

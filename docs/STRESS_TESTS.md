---
title: Stress tests
description: Latest sustained Respire and StackExchange.Redis stress-test results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Stress tests

:::info Automated results
Generated 2026-11-29 10:39 UTC from commit `1a796545811b`. See the [GitHub Actions run](https://github.com/thomhurst/Respire/actions/runs/46249621359) for logs, JSON results, and downloadable artifacts.
:::

3 min measured (+10s warmup) per scenario/client pass, 50 concurrent workers, 1,024 B values, .NET 11.0.0, Ubuntu 26.04.1 LTS.

## Throughput

<ComparisonBarChart
  title="Sustained throughput"
  description="Operations per second. Longer bars are better."
  format="integer"
  data={[{"label":"ping","other":219392,"respire":284373},{"label":"get","other":147678,"respire":225912},{"label":"set","other":158361,"respire":214855},{"label":"incr","other":191567,"respire":260103},{"label":"hash","other":74627,"respire":105198},{"label":"list","other":75252,"respire":93889},{"label":"mixed","other":144900,"respire":208737}]}
/>
| Scenario | StackExchange.Redis ops/s | Respire ops/s | Respire / StackExchange |
|---|---:|---:|---:|
| ping | 219,392 | 284,373 | 1.30x |
| get | 147,678 | 225,912 | 1.53x |
| set | 158,361 | 214,855 | 1.36x |
| incr | 191,567 | 260,103 | 1.36x |
| hash | 74,627 | 105,198 | 1.41x |
| list | 75,252 | 93,889 | 1.25x |
| mixed | 144,900 | 208,737 | 1.44x |

A ratio above 1.00x means Respire sustained more operations per second.

## Details

| Scenario | Client | Ops/s | p50 ms | p95 ms | p99 ms | p99.9 ms | Max ms | Errors | Alloc/op | Gen0/1/2 | GC pause s | CPU µs/op | Drift % | Status |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| ping | StackExchange.Redis | 219,392 | 0.210 | 0.430 | 0.650 | 1.370 | 16.8 | 0 | 504 B | 1194/597/2 | 2.04 | 7.4 | +1.7 | OK |
| ping | Respire | 284,373 | 0.170 | 0.260 | 0.440 | 0.710 | 3.9 | 0 | 184 B | 568/18/1 | 0.26 | 5.5 | -0.3 | OK |
| get | StackExchange.Redis | 147,678 | 0.320 | 0.610 | 0.860 | 1.360 | 5.1 | 0 | 3.61 KB | 6120/1314/2 | 3.51 | 11.1 | -0.9 | OK |
| get | Respire | 225,912 | 0.220 | 0.310 | 0.560 | 0.770 | 5.7 | 0 | 2.20 KB | 5552/19/2 | 2.33 | 6.4 | -2.0 | OK |
| set | StackExchange.Redis | 158,361 | 0.290 | 0.610 | 0.820 | 1.210 | 11.4 | 0 | 512 B | 876/294/2 | 1.37 | 9.2 | +4.4 | OK |
| set | Respire | 214,855 | 0.220 | 0.420 | 0.640 | 0.830 | 3.9 | 0 | 184 B | 430/18/2 | 0.22 | 6.8 | -1.1 | OK |
| incr | StackExchange.Redis | 191,567 | 0.250 | 0.480 | 0.700 | 0.960 | 6.1 | 0 | 553 B | 1146/384/2 | 1.49 | 8.1 | +3.9 | OK |
| incr | Respire | 260,103 | 0.190 | 0.270 | 0.440 | 0.720 | 4.1 | 0 | 184 B | 520/19/2 | 0.27 | 5.8 | +0.5 | OK |
| hash | StackExchange.Redis | 74,627 | 0.640 | 1.020 | 1.360 | 2.250 | 7.5 | 0 | 3.97 KB | 3445/842/2 | 3.06 | 20.6 | -4.5 | OK |
| hash | Respire | 105,198 | 0.470 | 0.650 | 0.910 | 1.170 | 4.3 | 0 | 2.28 KB | 2707/300/2 | 1.19 | 14.0 | -1.1 | OK |
| list | StackExchange.Redis | 75,252 | 0.640 | 1.000 | 1.280 | 1.970 | 5.9 | 0 | 3.93 KB | 3437/976/1 | 2.60 | 20.6 | +2.4 | OK |
| list | Respire | 93,889 | 0.520 | 0.790 | 1.010 | 1.350 | 4.7 | 0 | 2.31 KB | 2446/388/1 | 1.14 | 15.5 | -1.3 | OK |
| mixed | StackExchange.Redis | 144,900 | 0.320 | 0.630 | 0.870 | 1.440 | 5.4 | 0 | 2.70 KB | 4542/1356/2 | 2.99 | 10.8 | -2.1 | OK |
| mixed | Respire | 208,737 | 0.240 | 0.330 | 0.550 | 0.800 | 4.9 | 0 | 1.62 KB | 3777/180/2 | 1.71 | 7.0 | +0.5 | OK |

## Notes

- Latency is per operation as issued by the workload; composite scenarios (hash, list) time the pair as one operation.
- Alloc/op and CPU µs/op include a harness overhead that is identical for both clients.
- Drift compares the last-third average of per-second throughput samples against the first third; a sustained negative value indicates degradation over the run.

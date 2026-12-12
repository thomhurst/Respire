---
title: Stress tests
description: Latest sustained Respire and StackExchange.Redis stress-test results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Stress tests

:::info Automated results
Generated 2026-12-06 10:42 UTC from commit `f8e1b69c3dd6`. See the [GitHub Actions run](https://github.com/thomhurst/Respire/actions/runs/47635792493) for logs, JSON results, and downloadable artifacts.
:::

3 min measured (+10s warmup) per scenario/client pass, 50 concurrent workers, 1,024 B values, .NET 11.0.0, Ubuntu 26.04.1 LTS.

## Throughput

<ComparisonBarChart
  title="Sustained throughput"
  description="Operations per second. Longer bars are better."
  format="integer"
  data={[{"label":"ping","other":224019,"respire":323713},{"label":"get","other":165035,"respire":275986},{"label":"set","other":172389,"respire":245282},{"label":"incr","other":218221,"respire":327162},{"label":"hash","other":84906,"respire":133076},{"label":"list","other":84054,"respire":120626},{"label":"mixed","other":173926,"respire":282045}]}
/>
| Scenario | StackExchange.Redis ops/s | Respire ops/s | Respire / StackExchange |
|---|---:|---:|---:|
| ping | 224,019 | 323,713 | 1.45x |
| get | 165,035 | 275,986 | 1.67x |
| set | 172,389 | 245,282 | 1.42x |
| incr | 218,221 | 327,162 | 1.50x |
| hash | 84,906 | 133,076 | 1.57x |
| list | 84,054 | 120,626 | 1.44x |
| mixed | 173,926 | 282,045 | 1.62x |

A ratio above 1.00x means Respire sustained more operations per second.

## Details

| Scenario | Client | Ops/s | p50 ms | p95 ms | p99 ms | p99.9 ms | Max ms | Errors | Alloc/op | Gen0/1/2 | GC pause s | CPU µs/op | Drift % | Status |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| ping | StackExchange.Redis | 224,019 | 0.180 | 0.510 | 0.640 | 1.800 | 9.6 | 0 | 502 B | 1215/608/2 | 1.54 | 6.5 | +2.7 | OK |
| ping | Respire | 323,713 | 0.140 | 0.340 | 0.540 | 0.690 | 6.5 | 0 | 184 B | 647/19/2 | 0.28 | 5.3 | +3.1 | OK |
| get | StackExchange.Redis | 165,035 | 0.270 | 0.610 | 0.810 | 1.380 | 7.0 | 0 | 3.61 KB | 6790/1862/2 | 3.48 | 9.0 | -5.9 | OK |
| get | Respire | 275,986 | 0.170 | 0.350 | 0.580 | 0.790 | 6.1 | 0 | 2.20 KB | 6776/19/2 | 2.86 | 5.6 | +14.5 | OK |
| set | StackExchange.Redis | 172,389 | 0.250 | 0.610 | 0.740 | 1.710 | 6.2 | 0 | 510 B | 950/297/2 | 1.07 | 7.8 | +4.2 | OK |
| set | Respire | 245,282 | 0.180 | 0.460 | 0.620 | 0.850 | 6.1 | 0 | 184 B | 491/18/2 | 0.25 | 6.0 | -14.7 | OK |
| incr | StackExchange.Redis | 218,221 | 0.200 | 0.500 | 0.650 | 1.080 | 6.4 | 0 | 551 B | 1301/435/2 | 1.43 | 6.7 | +0.4 | OK |
| incr | Respire | 327,162 | 0.140 | 0.270 | 0.490 | 0.660 | 4.3 | 0 | 184 B | 654/19/2 | 0.32 | 4.6 | -0.8 | OK |
| hash | StackExchange.Redis | 84,906 | 0.550 | 0.900 | 1.270 | 1.990 | 6.4 | 0 | 3.97 KB | 3891/970/2 | 2.74 | 17.6 | +9.9 | OK |
| hash | Respire | 133,076 | 0.340 | 0.690 | 0.820 | 1.180 | 4.1 | 0 | 2.28 KB | 3416/428/1 | 1.54 | 10.5 | +0.5 | OK |
| list | StackExchange.Redis | 84,054 | 0.560 | 0.900 | 1.250 | 2.010 | 9.3 | 0 | 3.93 KB | 3799/1267/2 | 2.11 | 17.0 | +2.5 | OK |
| list | Respire | 120,626 | 0.380 | 0.740 | 0.880 | 1.270 | 6.3 | 0 | 2.31 KB | 3131/18/2 | 1.31 | 12.0 | +7.8 | OK |
| mixed | StackExchange.Redis | 173,926 | 0.250 | 0.570 | 0.770 | 1.560 | 5.8 | 0 | 2.70 KB | 5423/911/2 | 4.20 | 8.6 | +3.1 | OK |
| mixed | Respire | 282,045 | 0.170 | 0.260 | 0.520 | 0.700 | 3.7 | 0 | 1.62 KB | 5102/484/2 | 2.21 | 5.2 | -5.1 | OK |

## Notes

- Latency is per operation as issued by the workload; composite scenarios (hash, list) time the pair as one operation.
- These results predate the harness fairness fixes: in this run StackExchange.Redis used RESP2 while Respire used RESP3, and the StackExchange.Redis adapter added one extra async state machine per call in the get, incr, hash, list and mixed scenarios. The next scheduled run replaces this page.
- Drift compares the last-third average of per-second throughput samples against the first third; a sustained negative value indicates degradation over the run.

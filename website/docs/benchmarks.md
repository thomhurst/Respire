---
title: Benchmarks
description: Latest automated Respire and StackExchange.Redis benchmark results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Benchmarks

:::info Automated results
Generated 2026-12-18 23:57 UTC from commit `6ad361c887e3`. These results are refreshed weekly.
:::

StackExchange.Redis is the baseline. A ratio below `1.00` means Respire completed the operation faster.

## Visual comparison

Both clients' client-side caches enabled, with RESP3 broadcast tracking: a repeated GET answered from local memory on each client.

<ComparisonBarChart
  title="Client-cache hit time, both clients — net11.0"
  description="StackExchange.Redis and Respire client-cache hits. Shorter bars are faster."
  format="duration-ns"
  otherLabel="StackExchange.Redis cache hit"
  respireLabel="Respire cache hit"
  scale="group"
  showRatio
  data={[{"label":"GET hit","other":152.67,"respire":96.83},{"label":"GET missing hit","other":114.83,"respire":95.47}]}
/>

StackExchange.Redis values here are ordinary server reads, with its client cache off. Respire server reads are included for a like-for-like uncached comparison.

<ComparisonBarChart
  title="Client-cache hit time — net11.0"
  description="StackExchange.Redis and Respire server reads vs Respire client-cache hit. Shorter bars are faster."
  format="duration-ns"
  respireLabel="Respire cache hit"
  scale="group"
  showRatio
  data={[{"label":"EXISTS hot","other":19746.4,"respire":215.7,"respireServer":17917.5},{"label":"GET hot","other":20054.3,"respire":102.9,"respireServer":17778.2},{"label":"GET missing hot","other":19795.7,"respire":105.3,"respireServer":17781.4},{"label":"HGET hot","other":20728.4,"respire":274.7,"respireServer":18413.9}]}
/>

<ComparisonBarChart
  title="Selected operation time — net11.0"
  description="Mean time. Shorter bars are faster."
  format="duration-ns"
  scale="group"
  showRatio
  data={[{"label":"GET","other":20413.3,"respire":18660.7},{"label":"GET x200 auto-pipelined","other":982.6,"respire":704.9},{"label":"GET x200 batch","other":1117.7,"respire":889.6},{"label":"GET x50 concurrent","other":1676.7,"respire":1280.3},{"label":"HGET","other":21042.4,"respire":18086.2},{"label":"HSET","other":20790.4,"respire":18699.8},{"label":"LPUSH+LPOP","other":42688.5,"respire":37862.2},{"label":"SET 1KB","other":21079.5,"respire":18529.1}]}
/>

## net11.0

### ClientCacheComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.3 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                           | Missing | Mean      | Error    | StdDev   | Ratio | MannWhitney(5%) | Gen0   | Allocated | Alloc Ratio |
|--------------------------------- |-------- |----------:|---------:|---------:|------:|---------------- |-------:|----------:|------------:|
| **StackExchange_Get_ClientCacheHit** | **False**   | **152.67 ns** | **0.322 ns** | **0.302 ns** |  **1.00** | **Baseline**        | **0.0021** |     **112 B** |        **1.00** |
| Respire_Get_ClientCacheHit       | False   |  96.83 ns | 0.286 ns | 0.254 ns |  0.63 | Faster          |      - |         - |        0.00 |
|                                  |         |           |          |          |       |                 |        |           |             |
| **StackExchange_Get_ClientCacheHit** | **True**    | **114.83 ns** | **0.132 ns** | **0.117 ns** |  **1.00** | **Baseline**        |      **-** |         **-** |          **NA** |
| Respire_Get_ClientCacheHit       | True    |  95.47 ns | 0.043 ns | 0.040 ns |  0.83 | Faster          |      - |         - |          NA |

### ClientSideCachingBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.3 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                              | Categories      | Mean        | Error     | StdDev    | Op/s        | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|------------------------------------ |---------------- |------------:|----------:|----------:|------------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_Exists_ServerRead     | EXISTS hot      | 19,746.4 ns | 374.92 ns | 350.70 ns |    50,642.1 |  1.00 | Baseline        |    0.00 |     112 B |        1.00 |
| Respire_Exists_ServerRead           | EXISTS hot      | 17,917.5 ns | 347.48 ns | 400.15 ns |    55,811.4 |  0.91 | Faster          |    0.03 |         - |        0.00 |
| Respire_Exists_ClientCacheHit       | EXISTS hot      |    215.7 ns |   0.10 ns |   0.09 ns | 4,636,346.0 |  0.01 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |             |           |           |             |       |                 |         |           |             |
| StackExchange_Get_ServerRead        | GET hot         | 20,054.3 ns | 323.91 ns | 302.99 ns |    49,864.6 | 1.000 | Baseline        |    0.00 |     344 B |        1.00 |
| Respire_Get_ServerRead              | GET hot         | 17,778.2 ns | 336.39 ns | 387.39 ns |    56,248.7 | 0.887 | Faster          |    0.02 |     192 B |        0.56 |
| Respire_Get_ClientCacheHit          | GET hot         |    102.9 ns |   0.05 ns |   0.04 ns | 9,720,007.5 | 0.005 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |             |           |           |             |       |                 |         |           |             |
| StackExchange_GetMissing_ServerRead | GET missing hot | 19,795.7 ns | 393.27 ns | 497.36 ns |    50,516.0 | 1.000 | Baseline        |    0.00 |     232 B |        1.00 |
| Respire_GetMissing_ServerRead       | GET missing hot | 17,781.4 ns | 271.48 ns | 253.94 ns |    56,238.6 | 0.899 | Faster          |    0.03 |     128 B |        0.55 |
| Respire_GetMissing_ClientCacheHit   | GET missing hot |    105.3 ns |   0.56 ns |   0.52 ns | 9,493,688.7 | 0.005 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |             |           |           |             |       |                 |         |           |             |
| StackExchange_HGet_ServerRead       | HGET hot        | 20,728.4 ns | 296.68 ns | 277.51 ns |    48,243.1 |  1.00 | Baseline        |    0.00 |     344 B |        1.00 |
| Respire_HGet_ServerRead             | HGET hot        | 18,413.9 ns | 359.44 ns | 369.12 ns |    54,306.8 |  0.89 | Faster          |    0.02 |     192 B |        0.56 |
| Respire_HGet_ClientCacheHit         | HGET hot        |    274.7 ns |   1.42 ns |   1.33 ns | 3,640,881.8 |  0.01 | Faster          |    0.00 |         - |        0.00 |

### CommonOperationsBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.3 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                                     | Categories              | Mean        | Error     | StdDev      | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------------------------------- |------------------------ |------------:|----------:|------------:|------:|---------------- |--------:|-------:|-------:|----------:|------------:|
| StackExchange_Exists                       | EXISTS                  | 20,073.5 ns | 396.85 ns |   581.70 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Exists                             | EXISTS                  | 18,450.1 ns | 360.80 ns |   456.30 ns |  0.92 | Same            |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get                          | GET                     | 20,413.3 ns | 406.85 ns |   529.03 ns |  1.00 | Baseline        |    0.00 |      - |      - |     320 B |        1.00 |
| Respire_Get                                | GET                     | 18,660.7 ns | 364.77 ns |   486.95 ns |  0.91 | Faster          |    0.03 |      - |      - |     176 B |        0.55 |
| StackExchange_Get_ValueTaskApi             | GET                     | 20,593.7 ns | 407.52 ns |   381.20 ns |  1.01 | Same            |    0.03 |      - |      - |     264 B |        0.82 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_GetLong                      | GET long                | 20,349.4 ns | 358.28 ns |   335.14 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_GetLong                            | GET long                | 17,665.2 ns | 272.36 ns |   254.76 ns |  0.87 | Faster          |    0.02 |      - |      - |     128 B |        0.55 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_SteadyState              | GET x100 sequential     | 20,124.7 ns | 386.06 ns |   444.59 ns |  1.00 | Baseline        |    0.00 |      - |      - |     209 B |        1.00 |
| Respire_Get_SteadyState                    | GET x100 sequential     | 18,214.6 ns | 360.16 ns |   492.99 ns |  0.91 | Faster          |    0.03 |      - |      - |      49 B |        0.23 |
| StackExchange_Get_SteadyState_ValueTaskApi | GET x100 sequential     | 20,618.1 ns | 294.15 ns |   275.14 ns |  1.03 | Same            |    0.03 |      - |      - |     129 B |        0.62 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Pipelined                | GET x200 auto-pipelined |    982.6 ns |  10.76 ns |     8.98 ns |  1.00 | Baseline        |    0.00 | 0.0085 | 0.0037 |     465 B |        1.00 |
| Respire_Get_Pipelined                      | GET x200 auto-pipelined |    704.9 ns |  11.94 ns |    11.17 ns |  0.72 | Faster          |    0.01 |      - |      - |      49 B |        0.11 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Batch                    | GET x200 batch          |  1,117.7 ns |  22.21 ns |    28.88 ns |  1.00 | Baseline        |    0.00 | 0.0085 | 0.0037 |     466 B |        1.00 |
| Respire_Get_Batch                          | GET x200 batch          |    889.6 ns |  23.53 ns |    69.38 ns |  0.80 | Faster          |    0.07 | 0.0061 | 0.0012 |     337 B |        0.72 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Concurrent               | GET x50 concurrent      |  1,676.7 ns |  32.47 ns |    36.08 ns |  1.00 | Baseline        |    0.00 | 0.0049 |      - |     292 B |        1.00 |
| Respire_Get_Concurrent                     | GET x50 concurrent      |  1,280.3 ns |   5.86 ns |     4.58 ns |  0.76 | Faster          |    0.02 |      - |      - |      50 B |        0.17 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_HGet                         | HGET                    | 21,042.4 ns | 418.10 ns |   464.71 ns |  1.00 | Baseline        |    0.00 |      - |      - |     320 B |        1.00 |
| Respire_HGet                               | HGET                    | 18,086.2 ns | 330.57 ns |   309.21 ns |  0.86 | Faster          |    0.02 |      - |      - |     176 B |        0.55 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_HSet                         | HSET                    | 20,790.4 ns | 412.27 ns |   577.94 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_HSet                               | HSET                    | 18,699.8 ns | 256.23 ns |   239.68 ns |  0.90 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Incr                         | INCR                    | 20,434.1 ns | 316.98 ns |   296.50 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Incr                               | INCR                    | 18,763.0 ns | 361.82 ns |   530.36 ns |  0.92 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_LPushLPop                    | LPUSH+LPOP              | 42,688.5 ns | 479.00 ns |   448.06 ns |  1.00 | Baseline        |    0.00 |      - |      - |     443 B |        1.00 |
| Respire_LPushLPop                          | LPUSH+LPOP              | 37,862.2 ns | 734.80 ns |   687.33 ns |  0.89 | Faster          |    0.02 |      - |      - |     192 B |        0.43 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Ping                         | PING                    | 20,381.3 ns | 402.69 ns |   463.74 ns |  1.00 | Baseline        |    0.00 |      - |      - |     136 B |        1.00 |
| Respire_Ping                               | PING                    | 17,840.0 ns | 325.96 ns |   320.14 ns |  0.88 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Ping_SteadyState             | PING x100 sequential    | 20,044.1 ns | 336.39 ns |   314.66 ns |  1.00 | Baseline        |    0.00 |      - |      - |     137 B |       1.000 |
| Respire_Ping_SteadyState                   | PING x100 sequential    | 17,680.2 ns | 352.06 ns |   516.05 ns |  0.88 | Faster          |    0.03 |      - |      - |       1 B |       0.007 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_SAdd                         | SADD                    | 20,172.7 ns | 397.83 ns |   408.54 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_SAdd                               | SADD                    | 17,633.1 ns | 344.12 ns |   321.89 ns |  0.87 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_10KB                     | SET 10KB                | 23,714.9 ns | 470.98 ns |   560.67 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_10KB                           | SET 10KB                | 20,666.6 ns | 408.64 ns |   516.80 ns |  0.87 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_Small                    | SET 13B                 | 20,555.8 ns | 294.45 ns |   275.43 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_Small                          | SET 13B                 | 17,774.5 ns | 345.52 ns |   557.95 ns |  0.86 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_1KB                      | SET 1KB                 | 21,079.5 ns | 361.68 ns |   338.32 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_1KB                            | SET 1KB                 | 18,529.1 ns | 364.58 ns |   499.04 ns |  0.88 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_SteadyState              | SET x100 sequential     | 20,255.6 ns | 389.83 ns |   464.06 ns |  1.00 | Baseline        |    0.00 |      - |      - |     113 B |       1.000 |
| Respire_Set_SteadyState                    | SET x100 sequential     | 18,899.7 ns | 372.02 ns |   365.38 ns |  0.93 | Same            |    0.03 |      - |      - |       1 B |       0.009 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_SetDel                       | SET+DEL                 | 42,133.4 ns | 761.70 ns |   712.49 ns |  1.00 | Baseline        |    0.00 |      - |      - |     328 B |        1.00 |
| Respire_SetDel                             | SET+DEL                 | 36,710.9 ns | 729.14 ns | 1,257.74 ns |  0.87 | Faster          |    0.03 |      - |      - |     136 B |        0.41 |
|                                            |                         |             |           |             |       |                 |         |        |        |           |             |
| StackExchange_SIsMember                    | SISMEMBER               | 20,729.8 ns | 332.15 ns |   310.69 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_SIsMember                          | SISMEMBER               | 18,378.8 ns | 358.75 ns |   599.39 ns |  0.89 | Faster          |    0.03 |      - |      - |         - |        0.00 |

### PubSubComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.3 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                          | Mean     | Error    | StdDev   | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|-------------------------------- |---------:|---------:|---------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_PublishAndConsume | 30.84 μs | 0.563 μs | 0.527 μs |  1.00 | Baseline        |    0.00 |     606 B |        1.00 |
| Respire_PublishAndConsume       | 26.54 μs | 0.785 μs | 2.314 μs |  0.86 | Faster          |    0.08 |     336 B |        0.55 |

## Reading the results

These runs use shared Linux machines and a local Redis container, so expect some variation between runs. Before making an important decision, measure with your own payload sizes, concurrency, Redis deployment, and network.

---
title: Benchmarks
description: Latest automated Respire and StackExchange.Redis benchmark results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Benchmarks

:::info Automated results
Generated 2026-12-22 13:32 UTC from commit `6c636e499b6f`. These results are refreshed weekly.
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
  data={[{"label":"GET hit","other":160.91,"respire":81.3},{"label":"GET missing hit","other":110.03,"respire":93.59}]}
/>

StackExchange.Redis values here are ordinary server reads, with its client cache off. Respire server reads are included for a like-for-like uncached comparison.

<ComparisonBarChart
  title="Client-cache hit time — net11.0"
  description="StackExchange.Redis and Respire server reads vs Respire client-cache hit. Shorter bars are faster."
  format="duration-ns"
  respireLabel="Respire cache hit"
  scale="group"
  showRatio
  data={[{"label":"EXISTS hot","other":25723.76,"respire":95.74,"respireServer":22864.95},{"label":"GET hot","other":27723.29,"respire":88.81,"respireServer":25285.18},{"label":"GET missing hot","other":26120.19,"respire":88.62,"respireServer":21204.96},{"label":"HGET hot","other":26608.78,"respire":135.96,"respireServer":22958.48}]}
/>

<ComparisonBarChart
  title="Selected operation time — net11.0"
  description="Mean time. Shorter bars are faster."
  format="duration-ns"
  scale="group"
  showRatio
  data={[{"label":"GET","other":27023.6,"respire":21035.4},{"label":"GET x200 auto-pipelined","other":1292.6,"respire":757.1},{"label":"GET x200 batch","other":1282.4,"respire":606.0},{"label":"GET x50 concurrent","other":2066.9,"respire":1482.1},{"label":"HGET","other":26840.4,"respire":21554.5},{"label":"HSET","other":26865.5,"respire":21679.0},{"label":"LPUSH+LPOP","other":54633.5,"respire":45431.7},{"label":"SET 1KB","other":28503.0,"respire":23400.9}]}
/>

## net11.0

### ClientCacheComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.35 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                           | Missing | Mean      | Error    | StdDev   | Ratio | MannWhitney(5%) | Gen0   | Allocated | Alloc Ratio |
|--------------------------------- |-------- |----------:|---------:|---------:|------:|---------------- |-------:|----------:|------------:|
| **StackExchange_Get_ClientCacheHit** | **False**   | **160.91 ns** | **0.642 ns** | **0.569 ns** |  **1.00** | **Baseline**        | **0.0021** |     **112 B** |        **1.00** |
| Respire_Get_ClientCacheHit       | False   |  81.30 ns | 1.374 ns | 1.148 ns |  0.51 | Faster          |      - |         - |        0.00 |
|                                  |         |           |          |          |       |                 |        |           |             |
| **StackExchange_Get_ClientCacheHit** | **True**    | **110.03 ns** | **1.929 ns** | **1.804 ns** |  **1.00** | **Baseline**        |      **-** |         **-** |          **NA** |
| Respire_Get_ClientCacheHit       | True    |  93.59 ns | 0.726 ns | 0.679 ns |  0.85 | Faster          |      - |         - |          NA |

### ClientSideCachingBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.35 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                              | Categories      | Mean         | Error      | StdDev       | Op/s         | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|------------------------------------ |---------------- |-------------:|-----------:|-------------:|-------------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_Exists_ServerRead     | EXISTS hot      | 25,723.76 ns | 514.143 ns |   612.051 ns |     38,874.6 | 1.000 | Baseline        |    0.00 |     112 B |        1.00 |
| Respire_Exists_ServerRead           | EXISTS hot      | 22,864.95 ns | 652.332 ns | 1,923.415 ns |     43,735.1 | 0.889 | Same            |    0.08 |         - |        0.00 |
| Respire_Exists_ClientCacheHit       | EXISTS hot      |     95.74 ns |   0.450 ns |     0.421 ns | 10,445,026.5 | 0.004 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |              |              |       |                 |         |           |             |
| StackExchange_Get_ServerRead        | GET hot         | 27,723.29 ns | 551.000 ns | 1,470.731 ns |     36,070.8 | 1.000 | Baseline        |    0.00 |     344 B |        1.00 |
| Respire_Get_ServerRead              | GET hot         | 25,285.18 ns | 452.927 ns |   401.508 ns |     39,548.9 | 0.915 | Same            |    0.05 |     192 B |        0.56 |
| Respire_Get_ClientCacheHit          | GET hot         |     88.81 ns |   0.516 ns |     0.483 ns | 11,259,820.1 | 0.003 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |              |              |       |                 |         |           |             |
| StackExchange_GetMissing_ServerRead | GET missing hot | 26,120.19 ns | 495.762 ns |   841.842 ns |     38,284.6 | 1.000 | Baseline        |    0.00 |     232 B |        1.00 |
| Respire_GetMissing_ServerRead       | GET missing hot | 21,204.96 ns | 664.871 ns | 1,960.388 ns |     47,158.8 | 0.813 | Faster          |    0.08 |     128 B |        0.55 |
| Respire_GetMissing_ClientCacheHit   | GET missing hot |     88.62 ns |   0.788 ns |     0.737 ns | 11,284,660.6 | 0.003 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |              |              |       |                 |         |           |             |
| StackExchange_HGet_ServerRead       | HGET hot        | 26,608.78 ns | 496.279 ns |   509.642 ns |     37,581.6 | 1.000 | Baseline        |    0.00 |     344 B |        1.00 |
| Respire_HGet_ServerRead             | HGET hot        | 22,958.48 ns | 632.774 ns | 1,865.748 ns |     43,556.9 | 0.863 | Faster          |    0.07 |     192 B |        0.56 |
| Respire_HGet_ClientCacheHit         | HGET hot        |    135.96 ns |   0.765 ns |     0.715 ns |  7,355,066.5 | 0.005 | Faster          |    0.00 |         - |        0.00 |

### CommonOperationsBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.35 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                                     | Categories              | Mean        | Error       | StdDev      | Median      | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------------------------------- |------------------------ |------------:|------------:|------------:|------------:|------:|---------------- |--------:|-------:|-------:|----------:|------------:|
| StackExchange_Exists                       | EXISTS                  | 26,847.7 ns |   523.67 ns |   830.59 ns | 26,890.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Exists                             | EXISTS                  | 21,631.7 ns |   501.17 ns | 1,477.71 ns | 21,509.9 ns |  0.81 | Faster          |    0.06 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get                          | GET                     | 27,023.6 ns |   499.35 ns |   490.43 ns | 27,024.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     320 B |        1.00 |
| Respire_Get                                | GET                     | 21,035.4 ns |   584.71 ns | 1,714.85 ns | 21,148.6 ns |  0.78 | Faster          |    0.06 |      - |      - |     176 B |        0.55 |
| StackExchange_Get_ValueTaskApi             | GET                     | 27,357.2 ns |   545.09 ns | 1,023.81 ns | 27,197.1 ns |  1.01 | Same            |    0.04 |      - |      - |     264 B |        0.82 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_GetLong                      | GET long                | 26,982.7 ns |   523.43 ns | 1,069.23 ns | 27,095.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_GetLong                            | GET long                | 22,090.6 ns |   846.45 ns | 2,495.77 ns | 22,094.1 ns |  0.82 | Faster          |    0.10 |      - |      - |     128 B |        0.55 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_SteadyState              | GET x100 sequential     | 25,970.4 ns |   519.39 ns | 1,182.92 ns | 25,873.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     209 B |        1.00 |
| Respire_Get_SteadyState                    | GET x100 sequential     | 22,288.0 ns |   690.14 ns | 2,034.89 ns | 21,942.6 ns |  0.86 | Faster          |    0.09 |      - |      - |      49 B |        0.23 |
| StackExchange_Get_SteadyState_ValueTaskApi | GET x100 sequential     | 26,298.6 ns |   523.66 ns | 1,284.55 ns | 26,391.9 ns |  1.01 | Same            |    0.07 |      - |      - |     129 B |        0.62 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Pipelined                | GET x200 auto-pipelined |  1,292.6 ns |    25.14 ns |    25.82 ns |  1,298.2 ns |  1.00 | Baseline        |    0.00 | 0.0073 | 0.0024 |     469 B |        1.00 |
| Respire_Get_Pipelined                      | GET x200 auto-pipelined |    757.1 ns |    15.10 ns |    40.58 ns |    774.6 ns |  0.59 | Faster          |    0.03 |      - |      - |      49 B |        0.10 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Batch                    | GET x200 batch          |  1,282.4 ns |    24.86 ns |    31.44 ns |  1,280.9 ns |  1.00 | Baseline        |    0.00 | 0.0098 | 0.0049 |     523 B |        1.00 |
| Respire_Get_Batch                          | GET x200 batch          |    606.0 ns |    23.22 ns |    68.47 ns |    602.1 ns |  0.47 | Faster          |    0.05 | 0.0012 |      - |     106 B |        0.20 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Concurrent               | GET x50 concurrent      |  2,066.9 ns |    41.21 ns |    93.85 ns |  2,072.7 ns |  1.00 | Baseline        |    0.00 | 0.0049 |      - |     308 B |        1.00 |
| Respire_Get_Concurrent                     | GET x50 concurrent      |  1,482.1 ns |    26.75 ns |    22.34 ns |  1,486.6 ns |  0.72 | Faster          |    0.03 |      - |      - |      50 B |        0.16 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_HGet                         | HGET                    | 26,840.4 ns |   416.48 ns |   369.20 ns | 26,846.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     320 B |        1.00 |
| Respire_HGet                               | HGET                    | 21,554.5 ns |   517.63 ns | 1,509.94 ns | 21,320.7 ns |  0.80 | Faster          |    0.06 |      - |      - |     176 B |        0.55 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_HSet                         | HSET                    | 26,865.5 ns |   534.38 ns | 1,054.81 ns | 26,875.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_HSet                               | HSET                    | 21,679.0 ns |   780.86 ns | 2,302.38 ns | 20,888.0 ns |  0.81 | Faster          |    0.09 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Incr                         | INCR                    | 27,333.5 ns |   396.45 ns |   370.84 ns | 27,394.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Incr                               | INCR                    | 23,037.6 ns |   797.08 ns | 2,350.20 ns | 24,206.9 ns |  0.84 | Faster          |    0.09 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_LPushLPop                    | LPUSH+LPOP              | 54,633.5 ns | 1,079.53 ns | 1,680.70 ns | 55,067.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     438 B |        1.00 |
| Respire_LPushLPop                          | LPUSH+LPOP              | 45,431.7 ns | 1,200.58 ns | 3,539.95 ns | 44,268.1 ns |  0.83 | Faster          |    0.07 |      - |      - |     192 B |        0.44 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Ping                         | PING                    | 25,926.9 ns |   488.52 ns |   479.80 ns | 26,069.6 ns |  1.00 | Baseline        |    0.00 |      - |      - |     136 B |        1.00 |
| Respire_Ping                               | PING                    | 21,236.7 ns |   796.53 ns | 2,348.59 ns | 20,747.5 ns |  0.82 | Faster          |    0.09 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Ping_SteadyState             | PING x100 sequential    | 25,847.1 ns |   513.41 ns | 1,082.96 ns | 26,021.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     137 B |       1.000 |
| Respire_Ping_SteadyState                   | PING x100 sequential    | 21,850.1 ns |   527.71 ns | 1,539.36 ns | 21,719.2 ns |  0.85 | Faster          |    0.07 |      - |      - |       1 B |       0.007 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_SAdd                         | SADD                    | 27,154.7 ns |   540.24 ns | 1,487.99 ns | 27,201.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_SAdd                               | SADD                    | 20,757.6 ns |   414.14 ns | 1,015.89 ns | 20,786.2 ns |  0.77 | Faster          |    0.06 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_10KB                     | SET 10KB                | 32,307.4 ns |   644.67 ns | 1,880.55 ns | 32,499.6 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_10KB                           | SET 10KB                | 24,282.5 ns |   520.28 ns | 1,509.43 ns | 24,137.7 ns |  0.75 | Faster          |    0.06 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_Small                    | SET 13B                 | 26,061.5 ns |   498.89 ns |   648.70 ns | 25,916.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_Small                          | SET 13B                 | 20,469.5 ns |   406.93 ns |   840.38 ns | 20,360.6 ns |  0.79 | Faster          |    0.04 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_1KB                      | SET 1KB                 | 28,503.0 ns |   563.76 ns |   692.35 ns | 28,738.3 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_1KB                            | SET 1KB                 | 23,400.9 ns |   564.06 ns | 1,663.16 ns | 23,305.9 ns |  0.82 | Faster          |    0.06 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_SteadyState              | SET x100 sequential     | 25,431.8 ns |   498.36 ns |   698.63 ns | 25,615.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     113 B |       1.000 |
| Respire_Set_SteadyState                    | SET x100 sequential     | 21,254.7 ns |   598.30 ns | 1,754.72 ns | 20,794.4 ns |  0.84 | Faster          |    0.07 |      - |      - |       1 B |       0.009 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_SetDel                       | SET+DEL                 | 52,525.8 ns | 1,013.29 ns | 1,206.25 ns | 52,682.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     328 B |        1.00 |
| Respire_SetDel                             | SET+DEL                 | 43,113.8 ns | 1,350.60 ns | 3,961.07 ns | 42,578.4 ns |  0.82 | Faster          |    0.08 |      - |      - |     136 B |        0.41 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_SIsMember                    | SISMEMBER               | 25,557.1 ns |   503.35 ns |   494.35 ns | 25,573.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_SIsMember                          | SISMEMBER               | 22,861.0 ns |   642.30 ns | 1,893.85 ns | 22,984.7 ns |  0.89 | Same            |    0.08 |      - |      - |         - |        0.00 |

### PubSubComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.35 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                          | Mean     | Error    | StdDev   | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|-------------------------------- |---------:|---------:|---------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_PublishAndConsume | 36.60 μs | 0.719 μs | 1.435 μs |  1.00 | Baseline        |    0.00 |     599 B |        1.00 |
| Respire_PublishAndConsume       | 32.16 μs | 0.638 μs | 1.243 μs |  0.88 | Faster          |    0.05 |     248 B |        0.41 |

## Reading the results

These runs use shared Linux machines and a local Redis container, so expect some variation between runs. Before making an important decision, measure with your own payload sizes, concurrency, Redis deployment, and network.

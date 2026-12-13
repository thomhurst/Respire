---
title: Benchmarks
description: Latest automated Respire and StackExchange.Redis benchmark results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Benchmarks

:::info Automated results
Generated 2026-12-13 17:16 UTC from commit `9039d6195810`. These results are refreshed weekly.
:::

StackExchange.Redis is the baseline. A ratio below `1.00` means Respire completed the operation faster.

## Visual comparison

StackExchange.Redis has no built-in server-assisted client cache, so its values are ordinary server reads. Respire server reads are included for a like-for-like uncached comparison.

<ComparisonBarChart
  title="Client-cache hit time — net11.0"
  description="StackExchange.Redis and Respire server reads vs Respire client-cache hit. Shorter bars are faster."
  format="duration-ns"
  respireLabel="Respire cache hit"
  scale="group"
  showRatio
  data={[{"label":"EXISTS hot","other":20035.45,"respire":211.91,"respireServer":17677.39},{"label":"GET hot","other":20391.17,"respire":99.36,"respireServer":18290.34},{"label":"GET missing hot","other":20180.47,"respire":101.66,"respireServer":18120.23},{"label":"HGET hot","other":21468.77,"respire":259.57,"respireServer":18270.66}]}
/>

<ComparisonBarChart
  title="Selected operation time — net11.0"
  description="Mean time. Shorter bars are faster."
  format="duration-ns"
  scale="group"
  showRatio
  data={[{"label":"GET","other":20506.7,"respire":17560.7},{"label":"GET x200 auto-pipelined","other":759.2,"respire":630.7},{"label":"GET x200 batch","other":835.8,"respire":711.7},{"label":"GET x50 concurrent","other":1255.7,"respire":1190.9},{"label":"HGET","other":20583.9,"respire":17187.1},{"label":"HSET","other":20794.6,"respire":17754.7},{"label":"LPUSH+LPOP","other":41607.3,"respire":38312.2},{"label":"SET 1KB","other":22208.3,"respire":18993.1}]}
/>

## net11.0

### ClientSideCachingBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.42 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                              | Categories      | Mean         | Error      | StdDev     | Op/s         | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|------------------------------------ |---------------- |-------------:|-----------:|-----------:|-------------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_Exists_ServerRead     | EXISTS hot      | 20,035.45 ns | 396.557 ns | 472.073 ns |     49,911.5 |  1.00 | Baseline        |    0.00 |     232 B |        1.00 |
| Respire_Exists_ServerRead           | EXISTS hot      | 17,677.39 ns | 338.030 ns | 402.400 ns |     56,569.5 |  0.88 | Faster          |    0.03 |         - |        0.00 |
| Respire_Exists_ClientCacheHit       | EXISTS hot      |    211.91 ns |   1.683 ns |   1.574 ns |  4,719,069.4 |  0.01 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |            |              |       |                 |         |           |             |
| StackExchange_Get_ServerRead        | GET hot         | 20,391.17 ns | 118.237 ns | 110.599 ns |     49,040.8 | 1.000 | Baseline        |    0.00 |     472 B |        1.00 |
| Respire_Get_ServerRead              | GET hot         | 18,290.34 ns | 244.146 ns | 228.374 ns |     54,673.7 | 0.897 | Faster          |    0.01 |     192 B |        0.41 |
| Respire_Get_ClientCacheHit          | GET hot         |     99.36 ns |   0.638 ns |   0.597 ns | 10,064,212.4 | 0.005 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |            |              |       |                 |         |           |             |
| StackExchange_GetMissing_ServerRead | GET missing hot | 20,180.47 ns | 394.959 ns | 670.670 ns |     49,552.9 | 1.000 | Baseline        |    0.00 |     360 B |        1.00 |
| Respire_GetMissing_ServerRead       | GET missing hot | 18,120.23 ns | 362.327 ns | 444.970 ns |     55,186.9 | 0.899 | Faster          |    0.04 |     128 B |        0.36 |
| Respire_GetMissing_ClientCacheHit   | GET missing hot |    101.66 ns |   0.395 ns |   0.309 ns |  9,837,093.9 | 0.005 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |            |              |       |                 |         |           |             |
| StackExchange_HGet_ServerRead       | HGET hot        | 21,468.77 ns | 329.305 ns | 308.032 ns |     46,579.3 |  1.00 | Baseline        |    0.00 |     488 B |        1.00 |
| Respire_HGet_ServerRead             | HGET hot        | 18,270.66 ns | 342.043 ns | 351.253 ns |     54,732.6 |  0.85 | Faster          |    0.02 |     192 B |        0.39 |
| Respire_HGet_ClientCacheHit         | HGET hot        |    259.57 ns |   4.059 ns |   3.797 ns |  3,852,589.0 |  0.01 | Faster          |    0.00 |         - |        0.00 |

### CommonOperationsBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.42 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                         | Categories              | Mean        | Error     | StdDev      | Median      | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------------------- |------------------------ |------------:|----------:|------------:|------------:|------:|---------------- |--------:|-------:|-------:|----------:|------------:|
| StackExchange_Exists           | EXISTS                  | 20,122.4 ns | 389.12 ns |   416.35 ns | 20,288.7 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_Exists                 | EXISTS                  | 18,088.2 ns | 346.73 ns |   588.77 ns | 18,189.2 ns |  0.90 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get              | GET                     | 20,506.7 ns | 393.99 ns |   469.02 ns | 20,683.6 ns |  1.00 | Baseline        |    0.00 |      - |      - |     448 B |        1.00 |
| Respire_Get                    | GET                     | 17,560.7 ns | 343.27 ns |   446.35 ns | 17,516.4 ns |  0.86 | Faster          |    0.03 |      - |      - |     176 B |        0.39 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_GetLong          | GET long                | 19,647.3 ns | 354.38 ns |   331.49 ns | 19,712.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     360 B |        1.00 |
| Respire_GetLong                | GET long                | 17,715.2 ns | 309.79 ns |   289.77 ns | 17,803.0 ns |  0.90 | Faster          |    0.02 |      - |      - |     128 B |        0.36 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_SteadyState  | GET x100 sequential     | 19,631.6 ns | 133.11 ns |   124.51 ns | 19,637.1 ns |  1.00 | Baseline        |    0.00 |      - |      - |     337 B |        1.00 |
| Respire_Get_SteadyState        | GET x100 sequential     | 17,388.4 ns | 206.22 ns |   192.89 ns | 17,455.1 ns |  0.89 | Faster          |    0.01 |      - |      - |      49 B |        0.15 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Pipelined    | GET x200 auto-pipelined |    759.2 ns |   3.99 ns |     3.74 ns |    758.6 ns |  1.00 | Baseline        |    0.00 | 0.0195 | 0.0024 |     337 B |        1.00 |
| Respire_Get_Pipelined          | GET x200 auto-pipelined |    630.7 ns |   5.84 ns |     5.18 ns |    631.6 ns |  0.83 | Faster          |    0.01 | 0.0024 |      - |      49 B |        0.15 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Batch        | GET x200 batch          |    835.8 ns |  13.00 ns |    12.16 ns |    838.2 ns |  1.00 | Baseline        |    0.00 | 0.0220 | 0.0024 |     380 B |        1.00 |
| Respire_Get_Batch              | GET x200 batch          |    711.7 ns |  13.88 ns |    17.55 ns |    713.0 ns |  0.85 | Faster          |    0.02 | 0.0195 | 0.0049 |     337 B |        0.89 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Concurrent   | GET x50 concurrent      |  1,255.7 ns |  19.93 ns |    18.64 ns |  1,264.7 ns |  1.00 | Baseline        |    0.00 | 0.0195 |      - |     338 B |        1.00 |
| Respire_Get_Concurrent         | GET x50 concurrent      |  1,190.9 ns |  24.78 ns |    21.97 ns |  1,195.8 ns |  0.95 | Same            |    0.02 | 0.0024 |      - |      50 B |        0.15 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_HGet             | HGET                    | 20,583.9 ns | 411.20 ns |   548.93 ns | 20,749.1 ns |  1.00 | Baseline        |    0.00 |      - |      - |     464 B |        1.00 |
| Respire_HGet                   | HGET                    | 17,187.1 ns | 334.41 ns |   398.09 ns | 17,241.4 ns |  0.84 | Faster          |    0.03 |      - |      - |     176 B |        0.38 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_HSet             | HSET                    | 20,794.6 ns | 213.06 ns |   199.30 ns | 20,844.6 ns |  1.00 | Baseline        |    0.00 |      - |      - |     264 B |        1.00 |
| Respire_HSet                   | HSET                    | 17,754.7 ns | 343.46 ns |   337.32 ns | 17,783.9 ns |  0.85 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Incr             | INCR                    | 19,497.6 ns | 354.88 ns |   331.96 ns | 19,615.7 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_Incr                   | INCR                    | 18,032.8 ns | 357.34 ns |   616.40 ns | 18,089.8 ns |  0.93 | Same            |    0.03 |      - |      - |         - |        0.00 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_LPushLPop        | LPUSH+LPOP              | 41,607.3 ns | 826.82 ns | 1,426.22 ns | 42,096.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     696 B |        1.00 |
| Respire_LPushLPop              | LPUSH+LPOP              | 38,312.2 ns | 700.37 ns | 1,244.90 ns | 38,703.1 ns |  0.92 | Faster          |    0.04 |      - |      - |     192 B |        0.28 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Ping             | PING                    | 20,364.0 ns | 360.24 ns |   336.97 ns | 20,227.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     240 B |        1.00 |
| Respire_Ping                   | PING                    | 17,688.1 ns | 317.96 ns |   620.15 ns | 17,661.5 ns |  0.87 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Ping_SteadyState | PING x100 sequential    | 19,421.0 ns | 383.05 ns |   680.88 ns | 19,731.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     241 B |       1.000 |
| Respire_Ping_SteadyState       | PING x100 sequential    | 18,202.2 ns | 353.65 ns |   581.05 ns | 18,343.9 ns |  0.94 | Same            |    0.04 |      - |      - |       1 B |       0.004 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_SAdd             | SADD                    | 21,146.6 ns | 267.71 ns |   237.31 ns | 21,165.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_SAdd                   | SADD                    | 18,414.5 ns | 347.92 ns |   627.37 ns | 18,421.3 ns |  0.87 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_10KB         | SET 10KB                | 25,565.0 ns | 128.91 ns |   120.59 ns | 25,579.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_Set_10KB               | SET 10KB                | 20,994.6 ns | 284.59 ns |   252.28 ns | 21,064.7 ns |  0.82 | Faster          |    0.01 |      - |      - |         - |        0.00 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_Small        | SET 13B                 | 21,283.3 ns | 337.01 ns |   315.24 ns | 21,415.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_Set_Small              | SET 13B                 | 18,327.6 ns | 215.52 ns |   201.60 ns | 18,376.8 ns |  0.86 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_1KB          | SET 1KB                 | 22,208.3 ns | 155.46 ns |   137.81 ns | 22,234.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_Set_1KB                | SET 1KB                 | 18,993.1 ns | 373.68 ns |   430.33 ns | 19,112.0 ns |  0.86 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_SteadyState  | SET x100 sequential     | 20,993.2 ns | 400.35 ns |   374.49 ns | 21,066.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     249 B |       1.000 |
| Respire_Set_SteadyState        | SET x100 sequential     | 18,190.0 ns | 320.06 ns |   299.38 ns | 18,321.9 ns |  0.87 | Faster          |    0.02 |      - |      - |       1 B |       0.004 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_SetDel           | SET+DEL                 | 43,047.6 ns | 185.69 ns |   164.60 ns | 43,021.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     584 B |        1.00 |
| Respire_SetDel                 | SET+DEL                 | 37,749.5 ns | 743.56 ns | 1,432.59 ns | 37,877.9 ns |  0.88 | Faster          |    0.03 |      - |      - |     136 B |        0.23 |
|                                |                         |             |           |             |             |       |                 |         |        |        |           |             |
| StackExchange_SIsMember        | SISMEMBER               | 21,596.3 ns | 123.10 ns |    96.10 ns | 21,594.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_SIsMember              | SISMEMBER               | 18,151.7 ns | 357.55 ns |   501.24 ns | 18,351.1 ns |  0.84 | Faster          |    0.02 |      - |      - |         - |        0.00 |

### PubSubComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.42 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                          | Mean     | Error    | StdDev   | Median   | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|-------------------------------- |---------:|---------:|---------:|---------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_PublishAndConsume | 31.50 μs | 0.448 μs | 0.419 μs | 31.60 μs |  1.00 | Baseline        |    0.00 |     608 B |        1.00 |
| Respire_PublishAndConsume       | 29.17 μs | 0.843 μs | 2.486 μs | 30.71 μs |  0.93 | Same            |    0.08 |     336 B |        0.55 |

## Reading the results

These runs use shared Linux machines and a local Redis container, so expect some variation between runs. Before making an important decision, measure with your own payload sizes, concurrency, Redis deployment, and network.

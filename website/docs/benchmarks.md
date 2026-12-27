---
title: Benchmarks
description: Latest automated Respire and StackExchange.Redis benchmark results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Benchmarks

:::info Automated results
Generated 2026-12-27 10:02 UTC from commit `224f86181613`. These results are refreshed weekly.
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
  data={[{"label":"GET hit","other":158.43,"respire":89.75},{"label":"GET missing hit","other":113.71,"respire":88.67}]}
/>

StackExchange.Redis values here are ordinary server reads, with its client cache off. Respire server reads are included for a like-for-like uncached comparison.

<ComparisonBarChart
  title="Client-cache hit time — net11.0"
  description="StackExchange.Redis and Respire server reads vs Respire client-cache hit. Shorter bars are faster."
  format="duration-ns"
  respireLabel="Respire cache hit"
  scale="group"
  showRatio
  data={[{"label":"EXISTS hot","other":20234.16,"respire":100.71,"respireServer":17633.55},{"label":"GET hot","other":20421.21,"respire":88.53,"respireServer":17896.61},{"label":"GET missing hot","other":20295.94,"respire":89.22,"respireServer":17286.05},{"label":"HGET hot","other":21471.14,"respire":138.0,"respireServer":19256.0}]}
/>

<ComparisonBarChart
  title="Selected operation time — net11.0"
  description="Mean time. Shorter bars are faster."
  format="duration-ns"
  scale="group"
  showRatio
  data={[{"label":"GET","other":21171.7,"respire":18910.6},{"label":"GET x200 auto-pipelined","other":933.9,"respire":646.4},{"label":"GET x200 batch","other":995.6,"respire":491.7},{"label":"GET x50 concurrent","other":1620.8,"respire":1192.7},{"label":"HGET","other":20188.4,"respire":18361.6},{"label":"HSET","other":20330.1,"respire":18004.8},{"label":"LPUSH+LPOP","other":42441.2,"respire":37786.5},{"label":"SET 1KB","other":21022.3,"respire":18342.8}]}
/>

## net11.0

### ClientCacheComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.29 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                           | Missing | Mean      | Error    | StdDev   | Ratio | MannWhitney(5%) | Gen0   | Allocated | Alloc Ratio |
|--------------------------------- |-------- |----------:|---------:|---------:|------:|---------------- |-------:|----------:|------------:|
| **StackExchange_Get_ClientCacheHit** | **False**   | **158.43 ns** | **1.970 ns** | **1.843 ns** |  **1.00** | **Baseline**        | **0.0021** |     **112 B** |        **1.00** |
| Respire_Get_ClientCacheHit       | False   |  89.75 ns | 0.420 ns | 0.373 ns |  0.57 | Faster          |      - |         - |        0.00 |
|                                  |         |           |          |          |       |                 |        |           |             |
| **StackExchange_Get_ClientCacheHit** | **True**    | **113.71 ns** | **1.728 ns** | **1.617 ns** |  **1.00** | **Baseline**        |      **-** |         **-** |          **NA** |
| Respire_Get_ClientCacheHit       | True    |  88.67 ns | 0.576 ns | 0.538 ns |  0.78 | Faster          |      - |         - |          NA |

### ClientSideCachingBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.29 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                              | Categories      | Mean         | Error      | StdDev     | Op/s         | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|------------------------------------ |---------------- |-------------:|-----------:|-----------:|-------------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_Exists_ServerRead     | EXISTS hot      | 20,234.16 ns | 400.053 ns | 410.825 ns |     49,421.4 | 1.000 | Baseline        |    0.00 |     112 B |        1.00 |
| Respire_Exists_ServerRead           | EXISTS hot      | 17,633.55 ns | 342.714 ns | 563.089 ns |     56,710.1 | 0.872 | Faster          |    0.03 |         - |        0.00 |
| Respire_Exists_ClientCacheHit       | EXISTS hot      |    100.71 ns |   0.141 ns |   0.132 ns |  9,929,664.6 | 0.005 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |            |              |       |                 |         |           |             |
| StackExchange_Get_ServerRead        | GET hot         | 20,421.21 ns | 393.479 ns | 421.018 ns |     48,968.7 | 1.000 | Baseline        |    0.00 |     344 B |        1.00 |
| Respire_Get_ServerRead              | GET hot         | 17,896.61 ns | 356.033 ns | 450.268 ns |     55,876.5 | 0.877 | Faster          |    0.03 |     192 B |        0.56 |
| Respire_Get_ClientCacheHit          | GET hot         |     88.53 ns |   0.080 ns |   0.075 ns | 11,295,577.6 | 0.004 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |            |              |       |                 |         |           |             |
| StackExchange_GetMissing_ServerRead | GET missing hot | 20,295.94 ns | 376.669 ns | 352.336 ns |     49,270.9 | 1.000 | Baseline        |    0.00 |     232 B |        1.00 |
| Respire_GetMissing_ServerRead       | GET missing hot | 17,286.05 ns | 294.206 ns | 260.806 ns |     57,850.1 | 0.852 | Faster          |    0.02 |     128 B |        0.55 |
| Respire_GetMissing_ClientCacheHit   | GET missing hot |     89.22 ns |   0.060 ns |   0.056 ns | 11,208,331.2 | 0.004 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |            |              |       |                 |         |           |             |
| StackExchange_HGet_ServerRead       | HGET hot        | 21,471.14 ns | 418.204 ns | 410.732 ns |     46,574.1 | 1.000 | Baseline        |    0.00 |     344 B |        1.00 |
| Respire_HGet_ServerRead             | HGET hot        | 19,256.00 ns | 383.865 ns | 485.467 ns |     51,931.9 | 0.897 | Faster          |    0.03 |     192 B |        0.56 |
| Respire_HGet_ClientCacheHit         | HGET hot        |    138.00 ns |   0.515 ns |   0.457 ns |  7,246,169.0 | 0.006 | Faster          |    0.00 |         - |        0.00 |

### CommonOperationsBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.29 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                                     | Categories              | Mean        | Error     | StdDev    | Median      | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------------------------------- |------------------------ |------------:|----------:|----------:|------------:|------:|---------------- |--------:|-------:|-------:|----------:|------------:|
| StackExchange_Exists                       | EXISTS                  | 20,636.8 ns | 403.29 ns | 414.15 ns | 20,670.1 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Exists                             | EXISTS                  | 18,355.3 ns | 301.12 ns | 266.94 ns | 18,385.3 ns |  0.89 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get                          | GET                     | 21,171.7 ns | 122.29 ns | 102.12 ns | 21,197.1 ns |  1.00 | Baseline        |    0.00 |      - |      - |     320 B |        1.00 |
| Respire_Get                                | GET                     | 18,910.6 ns | 364.32 ns | 567.20 ns | 18,865.0 ns |  0.89 | Faster          |    0.03 |      - |      - |     176 B |        0.55 |
| StackExchange_Get_ValueTaskApi             | GET                     | 21,596.0 ns | 236.74 ns | 221.45 ns | 21,668.5 ns |  1.02 | Same            |    0.01 |      - |      - |     264 B |        0.82 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_GetLong                      | GET long                | 21,241.7 ns | 313.25 ns | 293.02 ns | 21,364.1 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_GetLong                            | GET long                | 18,751.3 ns | 363.29 ns | 388.72 ns | 18,703.9 ns |  0.88 | Faster          |    0.02 |      - |      - |     128 B |        0.55 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_SteadyState              | GET x100 sequential     | 20,821.4 ns | 246.61 ns | 230.68 ns | 20,884.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     209 B |        1.00 |
| Respire_Get_SteadyState                    | GET x100 sequential     | 18,734.7 ns | 274.99 ns | 257.23 ns | 18,692.4 ns |  0.90 | Faster          |    0.02 |      - |      - |      49 B |        0.23 |
| StackExchange_Get_SteadyState_ValueTaskApi | GET x100 sequential     | 21,159.8 ns | 165.50 ns | 154.80 ns | 21,133.8 ns |  1.02 | Same            |    0.01 |      - |      - |     129 B |        0.62 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Pipelined                | GET x200 auto-pipelined |    933.9 ns |  18.33 ns |  18.82 ns |    938.1 ns |  1.00 | Baseline        |    0.00 | 0.0085 | 0.0049 |     465 B |        1.00 |
| Respire_Get_Pipelined                      | GET x200 auto-pipelined |    646.4 ns |  12.89 ns |  25.44 ns |    655.1 ns |  0.69 | Faster          |    0.03 |      - |      - |      49 B |        0.11 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Batch                    | GET x200 batch          |    995.6 ns |  15.38 ns |  14.39 ns |  1,001.8 ns |  1.00 | Baseline        |    0.00 | 0.0098 | 0.0049 |     520 B |        1.00 |
| Respire_Get_Batch                          | GET x200 batch          |    491.7 ns |   5.55 ns |   4.92 ns |    492.5 ns |  0.49 | Faster          |    0.01 | 0.0018 |      - |     106 B |        0.20 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Concurrent               | GET x50 concurrent      |  1,620.8 ns |  14.88 ns |  13.92 ns |  1,621.7 ns |  1.00 | Baseline        |    0.00 | 0.0049 |      - |     284 B |        1.00 |
| Respire_Get_Concurrent                     | GET x50 concurrent      |  1,192.7 ns |  26.09 ns |  76.92 ns |  1,243.3 ns |  0.74 | Faster          |    0.05 |      - |      - |      50 B |        0.18 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_HGet                         | HGET                    | 20,188.4 ns | 391.51 ns | 509.07 ns | 20,388.1 ns |  1.00 | Baseline        |    0.00 |      - |      - |     320 B |        1.00 |
| Respire_HGet                               | HGET                    | 18,361.6 ns | 366.50 ns | 632.19 ns | 18,578.7 ns |  0.91 | Faster          |    0.04 |      - |      - |     176 B |        0.55 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_HSet                         | HSET                    | 20,330.1 ns | 404.46 ns | 415.35 ns | 20,551.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_HSet                               | HSET                    | 18,004.8 ns | 358.33 ns | 557.88 ns | 17,883.6 ns |  0.89 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Incr                         | INCR                    | 20,516.2 ns | 241.60 ns | 226.00 ns | 20,530.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Incr                               | INCR                    | 18,339.2 ns | 343.12 ns | 367.14 ns | 18,390.2 ns |  0.89 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_LPushLPop                    | LPUSH+LPOP              | 42,441.2 ns | 584.93 ns | 547.15 ns | 42,569.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     445 B |        1.00 |
| Respire_LPushLPop                          | LPUSH+LPOP              | 37,786.5 ns | 732.89 ns | 978.39 ns | 38,170.7 ns |  0.89 | Faster          |    0.03 |      - |      - |     192 B |        0.43 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Ping                         | PING                    | 20,507.3 ns | 405.47 ns | 398.22 ns | 20,597.6 ns |  1.00 | Baseline        |    0.00 |      - |      - |     136 B |        1.00 |
| Respire_Ping                               | PING                    | 17,557.3 ns | 346.83 ns | 529.64 ns | 17,498.4 ns |  0.86 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Ping_SteadyState             | PING x100 sequential    | 20,017.1 ns | 202.26 ns | 189.20 ns | 20,002.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     137 B |       1.000 |
| Respire_Ping_SteadyState                   | PING x100 sequential    | 17,455.3 ns | 342.51 ns | 351.74 ns | 17,372.5 ns |  0.87 | Faster          |    0.02 |      - |      - |       1 B |       0.007 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_SAdd                         | SADD                    | 20,604.6 ns | 315.84 ns | 295.44 ns | 20,668.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_SAdd                               | SADD                    | 17,734.0 ns | 353.69 ns | 434.37 ns | 17,805.1 ns |  0.86 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_10KB                     | SET 10KB                | 24,290.6 ns | 396.41 ns | 370.80 ns | 24,406.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_10KB                           | SET 10KB                | 19,928.8 ns | 396.62 ns | 456.75 ns | 19,904.3 ns |  0.82 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_Small                    | SET 13B                 | 20,487.0 ns | 309.76 ns | 289.75 ns | 20,469.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_Small                          | SET 13B                 | 18,470.6 ns | 369.37 ns | 656.56 ns | 18,547.7 ns |  0.90 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_1KB                      | SET 1KB                 | 21,022.3 ns | 192.58 ns | 170.72 ns | 21,084.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_1KB                            | SET 1KB                 | 18,342.8 ns | 357.28 ns | 523.69 ns | 18,424.7 ns |  0.87 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_SteadyState              | SET x100 sequential     | 20,384.3 ns | 367.22 ns | 549.64 ns | 20,451.7 ns |  1.00 | Baseline        |    0.00 |      - |      - |     113 B |       1.000 |
| Respire_Set_SteadyState                    | SET x100 sequential     | 18,428.3 ns | 366.39 ns | 581.14 ns | 18,568.2 ns |  0.90 | Faster          |    0.04 |      - |      - |       1 B |       0.009 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_SetDel                       | SET+DEL                 | 41,765.7 ns | 554.22 ns | 518.42 ns | 42,000.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     328 B |        1.00 |
| Respire_SetDel                             | SET+DEL                 | 35,343.3 ns | 672.10 ns | 825.40 ns | 35,341.5 ns |  0.85 | Faster          |    0.02 |      - |      - |     136 B |        0.41 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_SIsMember                    | SISMEMBER               | 20,430.8 ns | 387.48 ns | 380.56 ns | 20,438.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_SIsMember                          | SISMEMBER               | 18,205.3 ns | 362.82 ns | 616.09 ns | 18,221.8 ns |  0.89 | Faster          |    0.03 |      - |      - |         - |        0.00 |

### PubSubComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.29 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                          | Mean     | Error    | StdDev   | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|-------------------------------- |---------:|---------:|---------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_PublishAndConsume | 29.38 μs | 0.585 μs | 0.858 μs |  1.00 | Baseline        |    0.00 |     605 B |        1.00 |
| Respire_PublishAndConsume       | 26.07 μs | 0.840 μs | 2.477 μs |  0.89 | Same            |    0.09 |     248 B |        0.41 |

## Reading the results

These runs use shared Linux machines and a local Redis container, so expect some variation between runs. Before making an important decision, measure with your own payload sizes, concurrency, Redis deployment, and network.

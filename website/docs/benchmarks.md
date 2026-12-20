---
title: Benchmarks
description: Latest automated Respire and StackExchange.Redis benchmark results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Benchmarks

:::info Automated results
Generated 2026-12-20 09:16 UTC from commit `e498241943b3`. These results are refreshed weekly.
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
  data={[{"label":"GET hit","other":153.77,"respire":78.11},{"label":"GET missing hit","other":115.18,"respire":79.31}]}
/>

StackExchange.Redis values here are ordinary server reads, with its client cache off. Respire server reads are included for a like-for-like uncached comparison.

<ComparisonBarChart
  title="Client-cache hit time — net11.0"
  description="StackExchange.Redis and Respire server reads vs Respire client-cache hit. Shorter bars are faster."
  format="duration-ns"
  respireLabel="Respire cache hit"
  scale="group"
  showRatio
  data={[{"label":"EXISTS hot","other":20413.67,"respire":165.47,"respireServer":17632.18},{"label":"GET hot","other":20294.58,"respire":84.79,"respireServer":18053.07},{"label":"GET missing hot","other":20225.35,"respire":88.66,"respireServer":18312.45},{"label":"HGET hot","other":20425.87,"respire":217.91,"respireServer":18269.94}]}
/>

<ComparisonBarChart
  title="Selected operation time — net11.0"
  description="Mean time. Shorter bars are faster."
  format="duration-ns"
  scale="group"
  showRatio
  data={[{"label":"GET","other":19863.6,"respire":17874.7},{"label":"GET x200 auto-pipelined","other":971.3,"respire":679.9},{"label":"GET x200 batch","other":1101.5,"respire":669.5},{"label":"GET x50 concurrent","other":1637.5,"respire":1238.0},{"label":"HGET","other":20726.4,"respire":17471.7},{"label":"HSET","other":20792.0,"respire":17037.4},{"label":"LPUSH+LPOP","other":41800.4,"respire":36754.8},{"label":"SET 1KB","other":20836.5,"respire":17568.2}]}
/>

## net11.0

### ClientCacheComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.33 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                           | Missing | Mean      | Error    | StdDev   | Ratio | MannWhitney(5%) | Gen0   | Allocated | Alloc Ratio |
|--------------------------------- |-------- |----------:|---------:|---------:|------:|---------------- |-------:|----------:|------------:|
| **StackExchange_Get_ClientCacheHit** | **False**   | **153.77 ns** | **0.585 ns** | **0.547 ns** |  **1.00** | **Baseline**        | **0.0021** |     **112 B** |        **1.00** |
| Respire_Get_ClientCacheHit       | False   |  78.11 ns | 0.213 ns | 0.199 ns |  0.51 | Faster          |      - |         - |        0.00 |
|                                  |         |           |          |          |       |                 |        |           |             |
| **StackExchange_Get_ClientCacheHit** | **True**    | **115.18 ns** | **0.180 ns** | **0.160 ns** |  **1.00** | **Baseline**        |      **-** |         **-** |          **NA** |
| Respire_Get_ClientCacheHit       | True    |  79.31 ns | 0.219 ns | 0.183 ns |  0.69 | Faster          |      - |         - |          NA |

### ClientSideCachingBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.33 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                              | Categories      | Mean         | Error      | StdDev     | Op/s         | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|------------------------------------ |---------------- |-------------:|-----------:|-----------:|-------------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_Exists_ServerRead     | EXISTS hot      | 20,413.67 ns | 288.612 ns | 269.968 ns |     48,986.8 | 1.000 | Baseline        |    0.00 |     112 B |        1.00 |
| Respire_Exists_ServerRead           | EXISTS hot      | 17,632.18 ns | 343.317 ns | 564.079 ns |     56,714.5 | 0.864 | Faster          |    0.03 |         - |        0.00 |
| Respire_Exists_ClientCacheHit       | EXISTS hot      |    165.47 ns |   0.133 ns |   0.104 ns |  6,043,554.8 | 0.008 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |            |              |       |                 |         |           |             |
| StackExchange_Get_ServerRead        | GET hot         | 20,294.58 ns | 298.858 ns | 279.552 ns |     49,274.2 | 1.000 | Baseline        |    0.00 |     344 B |        1.00 |
| Respire_Get_ServerRead              | GET hot         | 18,053.07 ns | 356.965 ns | 438.385 ns |     55,392.2 | 0.890 | Faster          |    0.02 |     192 B |        0.56 |
| Respire_Get_ClientCacheHit          | GET hot         |     84.79 ns |   0.055 ns |   0.051 ns | 11,794,281.0 | 0.004 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |            |              |       |                 |         |           |             |
| StackExchange_GetMissing_ServerRead | GET missing hot | 20,225.35 ns | 385.256 ns | 412.220 ns |     49,442.9 | 1.000 | Baseline        |    0.00 |     232 B |        1.00 |
| Respire_GetMissing_ServerRead       | GET missing hot | 18,312.45 ns | 361.751 ns | 584.160 ns |     54,607.7 | 0.906 | Faster          |    0.03 |     128 B |        0.55 |
| Respire_GetMissing_ClientCacheHit   | GET missing hot |     88.66 ns |   0.064 ns |   0.050 ns | 11,279,409.3 | 0.004 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |            |              |       |                 |         |           |             |
| StackExchange_HGet_ServerRead       | HGET hot        | 20,425.87 ns | 392.653 ns | 367.288 ns |     48,957.5 |  1.00 | Baseline        |    0.00 |     344 B |        1.00 |
| Respire_HGet_ServerRead             | HGET hot        | 18,269.94 ns | 358.292 ns | 578.574 ns |     54,734.7 |  0.89 | Faster          |    0.03 |     192 B |        0.56 |
| Respire_HGet_ClientCacheHit         | HGET hot        |    217.91 ns |   0.218 ns |   0.204 ns |  4,589,078.8 |  0.01 | Faster          |    0.00 |         - |        0.00 |

### CommonOperationsBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.33 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                                     | Categories              | Mean        | Error     | StdDev    | Median      | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------------------------------- |------------------------ |------------:|----------:|----------:|------------:|------:|---------------- |--------:|-------:|-------:|----------:|------------:|
| StackExchange_Exists                       | EXISTS                  | 20,355.2 ns | 381.03 ns | 356.42 ns | 20,425.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Exists                             | EXISTS                  | 17,669.8 ns | 351.68 ns | 547.52 ns | 17,642.8 ns |  0.87 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get                          | GET                     | 19,863.6 ns | 325.90 ns | 304.85 ns | 19,899.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     320 B |        1.00 |
| Respire_Get                                | GET                     | 17,874.7 ns | 356.22 ns | 333.21 ns | 17,948.8 ns |  0.90 | Faster          |    0.02 |      - |      - |     176 B |        0.55 |
| StackExchange_Get_ValueTaskApi             | GET                     | 20,219.4 ns | 382.77 ns | 409.56 ns | 20,397.1 ns |  1.02 | Same            |    0.03 |      - |      - |     264 B |        0.82 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_GetLong                      | GET long                | 20,158.0 ns | 173.12 ns | 161.93 ns | 20,149.1 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_GetLong                            | GET long                | 17,853.6 ns | 343.56 ns | 381.87 ns | 17,968.6 ns |  0.89 | Faster          |    0.02 |      - |      - |     128 B |        0.55 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_SteadyState              | GET x100 sequential     | 20,318.4 ns | 276.97 ns | 259.08 ns | 20,353.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     209 B |        1.00 |
| Respire_Get_SteadyState                    | GET x100 sequential     | 17,054.2 ns | 338.22 ns | 536.45 ns | 16,893.2 ns |  0.84 | Faster          |    0.03 |      - |      - |      49 B |        0.23 |
| StackExchange_Get_SteadyState_ValueTaskApi | GET x100 sequential     | 19,949.1 ns | 394.67 ns | 469.83 ns | 20,090.8 ns |  0.98 | Same            |    0.03 |      - |      - |     129 B |        0.62 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Pipelined                | GET x200 auto-pipelined |    971.3 ns |  11.88 ns |  11.12 ns |    969.9 ns |  1.00 | Baseline        |    0.00 | 0.0085 | 0.0037 |     465 B |        1.00 |
| Respire_Get_Pipelined                      | GET x200 auto-pipelined |    679.9 ns |   4.05 ns |   3.79 ns |    681.0 ns |  0.70 | Faster          |    0.01 |      - |      - |      49 B |        0.11 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Batch                    | GET x200 batch          |  1,101.5 ns |  21.70 ns |  20.30 ns |  1,109.1 ns |  1.00 | Baseline        |    0.00 | 0.0085 | 0.0037 |     466 B |        1.00 |
| Respire_Get_Batch                          | GET x200 batch          |    669.5 ns |  13.38 ns |  17.86 ns |    672.0 ns |  0.61 | Faster          |    0.02 | 0.0012 |      - |     114 B |        0.24 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Concurrent               | GET x50 concurrent      |  1,637.5 ns |  24.25 ns |  22.69 ns |  1,633.9 ns |  1.00 | Baseline        |    0.00 | 0.0049 |      - |     292 B |        1.00 |
| Respire_Get_Concurrent                     | GET x50 concurrent      |  1,238.0 ns |  16.56 ns |  15.49 ns |  1,242.2 ns |  0.76 | Faster          |    0.01 |      - |      - |      50 B |        0.17 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_HGet                         | HGET                    | 20,726.4 ns | 376.40 ns | 352.09 ns | 20,672.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     320 B |        1.00 |
| Respire_HGet                               | HGET                    | 17,471.7 ns | 348.37 ns | 695.73 ns | 17,145.9 ns |  0.84 | Faster          |    0.04 |      - |      - |     176 B |        0.55 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_HSet                         | HSET                    | 20,792.0 ns | 194.75 ns | 182.17 ns | 20,770.6 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_HSet                               | HSET                    | 17,037.4 ns | 336.88 ns | 483.14 ns | 17,068.7 ns |  0.82 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Incr                         | INCR                    | 20,392.0 ns | 386.76 ns | 429.88 ns | 20,581.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Incr                               | INCR                    | 18,127.7 ns | 362.51 ns | 339.10 ns | 18,245.6 ns |  0.89 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_LPushLPop                    | LPUSH+LPOP              | 41,800.4 ns | 310.28 ns | 290.23 ns | 41,853.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     443 B |        1.00 |
| Respire_LPushLPop                          | LPUSH+LPOP              | 36,754.8 ns | 569.61 ns | 532.81 ns | 36,826.6 ns |  0.88 | Faster          |    0.01 |      - |      - |     192 B |        0.43 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Ping                         | PING                    | 19,990.0 ns | 390.97 ns | 383.99 ns | 20,180.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     136 B |        1.00 |
| Respire_Ping                               | PING                    | 16,914.3 ns | 328.46 ns | 351.44 ns | 16,957.9 ns |  0.85 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Ping_SteadyState             | PING x100 sequential    | 20,003.1 ns | 353.95 ns | 331.09 ns | 20,105.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     137 B |       1.000 |
| Respire_Ping_SteadyState                   | PING x100 sequential    | 17,489.5 ns | 296.62 ns | 277.46 ns | 17,493.3 ns |  0.87 | Faster          |    0.02 |      - |      - |       1 B |       0.007 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_SAdd                         | SADD                    | 20,115.7 ns | 384.30 ns | 359.48 ns | 20,211.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_SAdd                               | SADD                    | 17,224.4 ns | 335.49 ns | 470.31 ns | 17,361.0 ns |  0.86 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_10KB                     | SET 10KB                | 24,075.8 ns | 427.18 ns | 399.58 ns | 24,203.3 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_10KB                           | SET 10KB                | 20,479.5 ns | 401.08 ns | 600.32 ns | 20,659.7 ns |  0.85 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_Small                    | SET 13B                 | 20,238.4 ns | 288.96 ns | 270.29 ns | 20,300.3 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_Small                          | SET 13B                 | 18,081.4 ns | 354.56 ns | 348.22 ns | 18,231.9 ns |  0.89 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_1KB                      | SET 1KB                 | 20,836.5 ns | 213.77 ns | 199.96 ns | 20,821.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_1KB                            | SET 1KB                 | 17,568.2 ns | 346.66 ns | 324.26 ns | 17,648.5 ns |  0.84 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_SteadyState              | SET x100 sequential     | 20,482.7 ns | 197.55 ns | 184.79 ns | 20,535.7 ns |  1.00 | Baseline        |    0.00 |      - |      - |     113 B |       1.000 |
| Respire_Set_SteadyState                    | SET x100 sequential     | 17,954.9 ns | 349.88 ns | 512.85 ns | 17,995.7 ns |  0.88 | Faster          |    0.03 |      - |      - |       1 B |       0.009 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_SetDel                       | SET+DEL                 | 40,779.2 ns | 645.91 ns | 604.18 ns | 40,780.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     328 B |        1.00 |
| Respire_SetDel                             | SET+DEL                 | 35,203.3 ns | 685.88 ns | 983.67 ns | 35,368.1 ns |  0.86 | Faster          |    0.03 |      - |      - |     136 B |        0.41 |
|                                            |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_SIsMember                    | SISMEMBER               | 20,237.1 ns | 349.45 ns | 326.87 ns | 20,388.6 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_SIsMember                          | SISMEMBER               | 17,899.8 ns | 344.52 ns | 368.63 ns | 18,017.0 ns |  0.88 | Faster          |    0.02 |      - |      - |         - |        0.00 |

### PubSubComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.33 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                          | Mean     | Error    | StdDev   | Median   | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|-------------------------------- |---------:|---------:|---------:|---------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_PublishAndConsume | 29.45 μs | 0.581 μs | 0.796 μs | 29.60 μs |  1.00 | Baseline        |    0.00 |     601 B |        1.00 |
| Respire_PublishAndConsume       | 26.92 μs | 0.699 μs | 2.061 μs | 27.86 μs |  0.91 | Same            |    0.07 |     248 B |        0.41 |

## Reading the results

These runs use shared Linux machines and a local Redis container, so expect some variation between runs. Before making an important decision, measure with your own payload sizes, concurrency, Redis deployment, and network.

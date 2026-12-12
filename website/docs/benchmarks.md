---
title: Benchmarks
description: Latest automated Respire and StackExchange.Redis benchmark results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Benchmarks

:::info Automated results
Generated 2026-12-12 11:19 UTC from commit `f8a953046d03`. These results are refreshed weekly.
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
  data={[{"label":"EXISTS hot","other":8051.0,"respire":155.09,"respireServer":7252.12},{"label":"GET hot","other":8296.62,"respire":79.68,"respireServer":7397.53},{"label":"GET missing hot","other":9493.79,"respire":81.16,"respireServer":7414.83},{"label":"HGET hot","other":9746.51,"respire":195.78,"respireServer":7678.36}]}
/>

<ComparisonBarChart
  title="Selected operation time — net11.0"
  description="Mean time. Shorter bars are faster."
  format="duration-ns"
  scale="group"
  showRatio
  data={[{"label":"GET","other":9669.7,"respire":7442.4},{"label":"GET x200 auto-pipelined","other":607.6,"respire":450.6},{"label":"GET x200 batch","other":620.3,"respire":558.7},{"label":"GET x50 concurrent","other":939.3,"respire":777.5},{"label":"HGET","other":8320.7,"respire":7459.8},{"label":"HSET","other":9840.3,"respire":7341.3},{"label":"LPUSH+LPOP","other":17304.8,"respire":15598.6},{"label":"SET 1KB","other":9746.5,"respire":7292.6}]}
/>

## net11.0

### ClientSideCachingBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD EPYC 4565P 4.29GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.5 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                              | Categories      | Mean        | Error      | StdDev     | Median      | Op/s         | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------------------ |---------------- |------------:|-----------:|-----------:|------------:|-------------:|------:|---------------- |--------:|-------:|----------:|------------:|
| StackExchange_Exists_ServerRead     | EXISTS hot      | 8,051.00 ns | 162.674 ns | 301.527 ns | 8,159.64 ns |    124,208.2 |  1.00 | Baseline        |    0.00 |      - |     232 B |        1.00 |
| Respire_Exists_ServerRead           | EXISTS hot      | 7,252.12 ns | 144.124 ns | 331.149 ns | 7,394.36 ns |    137,890.7 |  0.90 | Faster          |    0.05 |      - |         - |        0.00 |
| Respire_Exists_ClientCacheHit       | EXISTS hot      |   155.09 ns |   0.348 ns |   0.326 ns |   155.20 ns |  6,447,721.6 |  0.02 | Faster          |    0.00 |      - |         - |        0.00 |
|                                     |                 |             |            |            |             |              |       |                 |         |        |           |             |
| StackExchange_Get_ServerRead        | GET hot         | 8,296.62 ns | 173.318 ns | 206.323 ns | 8,348.93 ns |    120,531.0 | 1.000 | Baseline        |    0.00 | 0.0153 |     472 B |        1.00 |
| Respire_Get_ServerRead              | GET hot         | 7,397.53 ns | 146.726 ns | 303.015 ns | 7,463.43 ns |    135,180.3 | 0.892 | Faster          |    0.04 | 0.0076 |     192 B |        0.41 |
| Respire_Get_ClientCacheHit          | GET hot         |    79.68 ns |   0.134 ns |   0.125 ns |    79.69 ns | 12,549,637.8 | 0.010 | Faster          |    0.00 |      - |         - |        0.00 |
|                                     |                 |             |            |            |             |              |       |                 |         |        |           |             |
| StackExchange_GetMissing_ServerRead | GET missing hot | 9,493.79 ns | 161.493 ns | 151.061 ns | 9,511.48 ns |    105,332.0 | 1.000 | Baseline        |    0.00 | 0.0153 |     360 B |        1.00 |
| Respire_GetMissing_ServerRead       | GET missing hot | 7,414.83 ns | 146.915 ns | 365.869 ns | 7,475.64 ns |    134,864.9 | 0.781 | Faster          |    0.04 |      - |     128 B |        0.36 |
| Respire_GetMissing_ClientCacheHit   | GET missing hot |    81.16 ns |   0.126 ns |   0.118 ns |    81.11 ns | 12,320,583.0 | 0.009 | Faster          |    0.00 |      - |         - |        0.00 |
|                                     |                 |             |            |            |             |              |       |                 |         |        |           |             |
| StackExchange_HGet_ServerRead       | HGET hot        | 9,746.51 ns | 116.117 ns | 108.616 ns | 9,768.91 ns |    102,600.8 |  1.00 | Baseline        |    0.00 | 0.0153 |     488 B |        1.00 |
| Respire_HGet_ServerRead             | HGET hot        | 7,678.36 ns | 152.063 ns | 142.240 ns | 7,635.09 ns |    130,236.1 |  0.79 | Faster          |    0.02 |      - |     192 B |        0.39 |
| Respire_HGet_ClientCacheHit         | HGET hot        |   195.78 ns |   0.364 ns |   0.340 ns |   195.79 ns |  5,107,720.5 |  0.02 | Faster          |    0.00 |      - |         - |        0.00 |

### CommonOperationsBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD EPYC 4565P 4.29GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.5 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                         | Categories              | Mean        | Error     | StdDev    | Median      | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------------------- |------------------------ |------------:|----------:|----------:|------------:|------:|---------------- |--------:|-------:|-------:|----------:|------------:|
| StackExchange_Exists           | EXISTS                  |  8,135.5 ns | 156.51 ns | 219.41 ns |  8,194.7 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_Exists                 | EXISTS                  |  7,272.0 ns | 144.97 ns | 135.60 ns |  7,298.4 ns |  0.89 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get              | GET                     |  9,669.7 ns | 106.45 ns |  99.58 ns |  9,704.2 ns |  1.00 | Baseline        |    0.00 | 0.0153 |      - |     448 B |        1.00 |
| Respire_Get                    | GET                     |  7,442.4 ns | 147.86 ns | 305.35 ns |  7,574.0 ns |  0.77 | Faster          |    0.03 | 0.0076 |      - |     176 B |        0.39 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_GetLong          | GET long                |  8,164.6 ns | 161.44 ns | 265.25 ns |  8,255.2 ns |  1.00 | Baseline        |    0.00 | 0.0153 |      - |     360 B |        1.00 |
| Respire_GetLong                | GET long                |  7,432.1 ns | 148.57 ns | 319.82 ns |  7,522.6 ns |  0.91 | Faster          |    0.05 |      - |      - |     128 B |        0.36 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_SteadyState  | GET x100 sequential     |  8,187.5 ns | 161.42 ns | 165.77 ns |  8,224.4 ns |  1.00 | Baseline        |    0.00 | 0.0195 |      - |     337 B |        1.00 |
| Respire_Get_SteadyState        | GET x100 sequential     |  7,502.3 ns | 143.87 ns | 134.57 ns |  7,513.6 ns |  0.92 | Faster          |    0.03 |      - |      - |      49 B |        0.15 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Pipelined    | GET x200 auto-pipelined |    607.6 ns |   1.96 ns |   1.73 ns |    607.9 ns |  1.00 | Baseline        |    0.00 | 0.0201 | 0.0024 |     337 B |        1.00 |
| Respire_Get_Pipelined          | GET x200 auto-pipelined |    450.6 ns |   2.94 ns |   2.75 ns |    450.6 ns |  0.74 | Faster          |    0.00 | 0.0024 |      - |      49 B |        0.15 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Batch        | GET x200 batch          |    620.3 ns |   3.97 ns |   3.72 ns |    621.2 ns |  1.00 | Baseline        |    0.00 | 0.0220 | 0.0037 |     380 B |        1.00 |
| Respire_Get_Batch              | GET x200 batch          |    558.7 ns |   9.03 ns |   8.44 ns |    557.2 ns |  0.90 | Faster          |    0.01 | 0.0201 | 0.0049 |     337 B |        0.89 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Concurrent   | GET x50 concurrent      |    939.3 ns |   6.75 ns |   6.31 ns |    939.9 ns |  1.00 | Baseline        |    0.00 | 0.0195 |      - |     338 B |        1.00 |
| Respire_Get_Concurrent         | GET x50 concurrent      |    777.5 ns |  10.52 ns |   9.84 ns |    780.7 ns |  0.83 | Faster          |    0.01 | 0.0024 |      - |      50 B |        0.15 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_HGet             | HGET                    |  8,320.7 ns | 164.38 ns | 343.13 ns |  8,499.0 ns |  1.00 | Baseline        |    0.00 | 0.0153 |      - |     464 B |        1.00 |
| Respire_HGet                   | HGET                    |  7,459.8 ns | 148.08 ns | 263.22 ns |  7,526.3 ns |  0.90 | Faster          |    0.05 |      - |      - |     176 B |        0.38 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_HSet             | HSET                    |  9,840.3 ns | 113.01 ns | 105.71 ns |  9,797.4 ns |  1.00 | Baseline        |    0.00 | 0.0153 |      - |     264 B |        1.00 |
| Respire_HSet                   | HSET                    |  7,341.3 ns | 145.77 ns | 381.46 ns |  7,441.5 ns |  0.75 | Faster          |    0.04 |      - |      - |         - |        0.00 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Incr             | INCR                    |  8,078.2 ns | 159.01 ns | 290.76 ns |  8,214.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_Incr                   | INCR                    |  7,162.1 ns | 143.15 ns | 222.87 ns |  7,230.5 ns |  0.89 | Faster          |    0.04 |      - |      - |         - |        0.00 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_LPushLPop        | LPUSH+LPOP              | 17,304.8 ns | 336.98 ns | 449.86 ns | 17,409.6 ns |  1.00 | Baseline        |    0.00 | 0.0305 |      - |     696 B |        1.00 |
| Respire_LPushLPop              | LPUSH+LPOP              | 15,598.6 ns | 308.63 ns | 664.35 ns | 15,711.3 ns |  0.90 | Faster          |    0.05 |      - |      - |     192 B |        0.28 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Ping             | PING                    |  8,019.9 ns |  25.67 ns |  22.76 ns |  8,022.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     240 B |        1.00 |
| Respire_Ping                   | PING                    |  7,423.9 ns | 143.08 ns | 205.21 ns |  7,476.7 ns |  0.93 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Ping_SteadyState | PING x100 sequential    |  7,992.5 ns |  85.06 ns |  79.57 ns |  8,001.7 ns |  1.00 | Baseline        |    0.00 | 0.0098 |      - |     241 B |       1.000 |
| Respire_Ping_SteadyState       | PING x100 sequential    |  7,032.2 ns | 139.35 ns | 302.95 ns |  7,135.5 ns |  0.88 | Faster          |    0.04 |      - |      - |       1 B |       0.004 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_SAdd             | SADD                    |  9,458.9 ns | 179.66 ns | 206.90 ns |  9,551.3 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_SAdd                   | SADD                    |  7,093.5 ns | 140.70 ns | 274.42 ns |  7,139.9 ns |  0.75 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_10KB         | SET 10KB                | 10,781.7 ns | 121.50 ns | 113.66 ns | 10,791.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_Set_10KB               | SET 10KB                |  8,520.8 ns | 169.05 ns | 207.61 ns |  8,580.6 ns |  0.79 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_Small        | SET 13B                 |  8,434.0 ns |  39.32 ns |  36.78 ns |  8,435.0 ns |  1.00 | Baseline        |    0.00 | 0.0076 |      - |     248 B |        1.00 |
| Respire_Set_Small              | SET 13B                 |  7,395.9 ns | 144.25 ns | 241.00 ns |  7,451.7 ns |  0.88 | Faster          |    0.03 |      - |      - |         - |        0.00 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_1KB          | SET 1KB                 |  9,746.5 ns | 184.73 ns | 172.79 ns |  9,815.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_Set_1KB                | SET 1KB                 |  7,292.6 ns | 144.65 ns | 395.97 ns |  7,350.2 ns |  0.75 | Faster          |    0.04 |      - |      - |         - |        0.00 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_Set_SteadyState  | SET x100 sequential     |  8,399.4 ns | 166.60 ns | 264.24 ns |  8,512.2 ns |  1.00 | Baseline        |    0.00 | 0.0098 |      - |     249 B |       1.000 |
| Respire_Set_SteadyState        | SET x100 sequential     |  7,699.6 ns |  96.84 ns |  90.58 ns |  7,724.3 ns |  0.92 | Faster          |    0.03 |      - |      - |       1 B |       0.004 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_SetDel           | SET+DEL                 | 16,917.3 ns |  79.33 ns |  70.32 ns | 16,922.7 ns |  1.00 | Baseline        |    0.00 | 0.0305 |      - |     584 B |        1.00 |
| Respire_SetDel                 | SET+DEL                 | 14,846.2 ns | 290.11 ns | 537.74 ns | 14,926.2 ns |  0.88 | Faster          |    0.03 |      - |      - |     136 B |        0.23 |
|                                |                         |             |           |           |             |       |                 |         |        |        |           |             |
| StackExchange_SIsMember        | SISMEMBER               |  8,205.6 ns | 155.31 ns | 166.18 ns |  8,240.6 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_SIsMember              | SISMEMBER               |  7,085.1 ns | 140.68 ns | 238.89 ns |  7,147.3 ns |  0.86 | Faster          |    0.03 |      - |      - |         - |        0.00 |

### PubSubComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD EPYC 4565P 4.29GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.5 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                          | Mean     | Error    | StdDev   | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Allocated | Alloc Ratio |
|-------------------------------- |---------:|---------:|---------:|------:|---------------- |--------:|-------:|----------:|------------:|
| StackExchange_PublishAndConsume | 11.82 μs | 0.194 μs | 0.181 μs |  1.00 | Baseline        |    0.00 | 0.0305 |     608 B |        1.00 |
| Respire_PublishAndConsume       | 11.73 μs | 0.130 μs | 0.121 μs |  0.99 | Same            |    0.02 | 0.0153 |     336 B |        0.55 |

## Reading the results

These runs use shared Linux machines and a local Redis container, so expect some variation between runs. Before making an important decision, measure with your own payload sizes, concurrency, Redis deployment, and network.

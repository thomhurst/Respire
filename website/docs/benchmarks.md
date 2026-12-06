---
title: Benchmarks
description: Latest automated Respire and StackExchange.Redis benchmark results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Benchmarks

:::info Automated results
Generated 2026-12-06 11:45 UTC from commit `73d2f27ad916`. These results are refreshed weekly.
:::

StackExchange.Redis is the baseline. A ratio below `1.00` means Respire completed the operation faster.

Every benchmark ran 3 times, each time on a separate machine. Both clients in a run share that machine, so each run gives its own ratio. Read the median ratio: a single run on a shared machine can move by several percent.

## Visual comparison

Each pair of bars comes from the run whose Respire / StackExchange.Redis ratio is the median of all runs.

StackExchange.Redis has no built-in server-assisted client cache, so its values are ordinary server reads. Respire server reads are included for a like-for-like uncached comparison.

<ComparisonBarChart
  title="Client-cache hit time — net11.0"
  description="StackExchange.Redis and Respire server reads vs Respire client-cache hit. Shorter bars are faster."
  format="duration-ns"
  respireLabel="Respire cache hit"
  scale="group"
  showRatio
  data={[{"label":"EXISTS hot","other":89174.5,"respire":285.3,"respireServer":83322.1},{"label":"GET hot","other":68142.47,"respire":92.86,"respireServer":62089.61},{"label":"GET missing hot","other":64081.26,"respire":92.03,"respireServer":62159.06},{"label":"HGET hot","other":93128.2,"respire":326.7,"respireServer":83423.1}]}
/>

<ComparisonBarChart
  title="Selected operation time — net11.0"
  description="Mean time. Shorter bars are faster."
  format="duration-ns"
  scale="group"
  showRatio
  data={[{"label":"GET","other":92071.0,"respire":83156.0},{"label":"GET x200 pipelined","other":1595.0,"respire":1361.0},{"label":"GET x50 concurrent","other":3266.0,"respire":3118.0},{"label":"HGET","other":93143.0,"respire":82932.0},{"label":"HSET","other":91708.0,"respire":83249.0},{"label":"LPUSH+LPOP","other":190504.0,"respire":170112.0},{"label":"SET 1KB","other":92811.0,"respire":83737.0}]}
/>

## Ratio across runs

- Run 1: AMD EPYC 9V74 3.69GHz
- Run 2: AMD EPYC 9V45 4.53GHz
- Run 3: AMD EPYC 9V74 3.69GHz

### ClientSideCachingBenchmarks

| Method | Categories | Run 1 | Run 2 | Run 3 | Median |
|---|---|---:|---:|---:|---:|
| Respire_Exists_ServerRead | EXISTS hot | 0.93 | 0.96 | 0.93 | **0.93** |
| Respire_Exists_ClientCacheHit | EXISTS hot | 0.00 | 0.00 | 0.00 | **0.00** |
| Respire_Get_ServerRead | GET hot | 0.89 | 0.91 | 0.90 | **0.90** |
| Respire_Get_ClientCacheHit | GET hot | 0.00 | 0.00 | 0.00 | **0.00** |
| Respire_GetMissing_ServerRead | GET missing hot | 0.91 | 0.97 | 0.92 | **0.92** |
| Respire_GetMissing_ClientCacheHit | GET missing hot | 0.00 | 0.00 | 0.00 | **0.00** |
| Respire_HGet_ServerRead | HGET hot | 0.90 | 0.94 | 0.88 | **0.90** |
| Respire_HGet_ClientCacheHit | HGET hot | 0.00 | 0.00 | 0.00 | **0.00** |

### CommonOperationsBenchmarks

| Method | Categories | Run 1 | Run 2 | Run 3 | Median |
|---|---|---:|---:|---:|---:|
| Respire_Exists | EXISTS | 0.92 | 0.96 | 0.94 | **0.94** |
| Respire_Get | GET | 0.90 | 0.95 | 0.90 | **0.90** |
| Respire_GetLong | GET long | 0.90 | 0.96 | 0.92 | **0.92** |
| Respire_Get_SteadyState | GET x100 sequential | 0.92 | 0.96 | 0.92 | **0.92** |
| Respire_Get_Pipelined | GET x200 pipelined | 0.85 | 0.86 | 0.85 | **0.85** |
| Respire_Get_Concurrent | GET x50 concurrent | 0.95 | 1.05 | 0.95 | **0.95** |
| Respire_HGet | HGET | 0.89 | 0.95 | 0.88 | **0.89** |
| Respire_HSet | HSET | 0.90 | 0.96 | 0.91 | **0.91** |
| Respire_Incr | INCR | 0.93 | 0.95 | 0.93 | **0.93** |
| Respire_LPushLPop | LPUSH+LPOP | 0.88 | 0.95 | 0.89 | **0.89** |
| Respire_Ping | PING | 0.94 | 0.98 | 0.94 | **0.94** |
| Respire_Ping_SteadyState | PING x100 sequential | 0.94 | 0.96 | 0.94 | **0.94** |
| Respire_SAdd | SADD | 0.90 | 0.96 | 0.93 | **0.93** |
| Respire_Set_10KB | SET 10KB | 0.87 | 0.93 | 0.88 | **0.88** |
| Respire_Set_Small | SET 13B | 0.92 | 0.94 | 0.92 | **0.92** |
| Respire_Set_1KB | SET 1KB | 0.90 | 0.95 | 0.90 | **0.90** |
| Respire_Set_SteadyState | SET x100 sequential | 0.92 | 0.93 | 0.93 | **0.93** |
| Respire_SetDel | SET+DEL | 0.90 | 0.97 | 0.89 | **0.90** |
| Respire_SIsMember | SISMEMBER | 0.90 | 0.96 | 0.92 | **0.92** |

### PubSubComparisonBenchmarks

| Method | Run 1 | Run 2 | Run 3 | Median |
|---|---:|---:|---:|---:|
| Respire_PublishAndConsume | 0.98 | 1.01 | 0.99 | **0.99** |

## net11.0

### ClientSideCachingBenchmarks

#### Run 1

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V74 3.69GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 11.82 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4
  Job-IDGKZI : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

IterationCount=15  LaunchCount=2  WarmupCount=10  

```
| Method                              | Categories      | Mean        | Error     | StdDev      | Op/s        | Ratio | MannWhitney(5%) | Allocated | Alloc Ratio |
|------------------------------------ |---------------- |------------:|----------:|------------:|------------:|------:|---------------- |----------:|------------:|
| StackExchange_Exists_ServerRead     | EXISTS hot      | 89,174.5 ns | 563.32 ns |   789.69 ns |    11,214.0 | 1.000 | Baseline        |     232 B |        1.00 |
| Respire_Exists_ServerRead           | EXISTS hot      | 83,322.1 ns | 325.47 ns |   445.51 ns |    12,001.6 | 0.934 | Faster          |         - |        0.00 |
| Respire_Exists_ClientCacheHit       | EXISTS hot      |    285.3 ns |   0.87 ns |     1.25 ns | 3,504,507.7 | 0.003 | Faster          |         - |        0.00 |
|                                     |                 |             |           |             |             |       |                 |           |             |
| StackExchange_Get_ServerRead        | GET hot         | 93,588.4 ns | 796.69 ns | 1,142.58 ns |    10,685.1 | 1.000 | Baseline        |     464 B |        1.00 |
| Respire_Get_ServerRead              | GET hot         | 83,498.6 ns | 357.07 ns |   488.77 ns |    11,976.3 | 0.892 | Faster          |      64 B |        0.14 |
| Respire_Get_ClientCacheHit          | GET hot         |    124.7 ns |   0.60 ns |     0.88 ns | 8,021,105.3 | 0.001 | Faster          |         - |        0.00 |
|                                     |                 |             |           |             |             |       |                 |           |             |
| StackExchange_GetMissing_ServerRead | GET missing hot | 90,888.8 ns | 517.79 ns |   758.97 ns |    11,002.5 | 1.000 | Baseline        |     352 B |        1.00 |
| Respire_GetMissing_ServerRead       | GET missing hot | 82,891.0 ns | 467.31 ns |   623.84 ns |    12,064.0 | 0.912 | Faster          |       6 B |        0.02 |
| Respire_GetMissing_ClientCacheHit   | GET missing hot |    132.7 ns |   0.29 ns |     0.42 ns | 7,535,545.6 | 0.001 | Faster          |         - |        0.00 |
|                                     |                 |             |           |             |             |       |                 |           |             |
| StackExchange_HGet_ServerRead       | HGET hot        | 93,128.2 ns | 527.95 ns |   757.18 ns |    10,737.9 | 1.000 | Baseline        |     480 B |        1.00 |
| Respire_HGet_ServerRead             | HGET hot        | 83,423.1 ns | 361.89 ns |   495.36 ns |    11,987.1 | 0.896 | Faster          |      64 B |        0.13 |
| Respire_HGet_ClientCacheHit         | HGET hot        |    326.7 ns |   1.81 ns |     2.60 ns | 3,060,791.7 | 0.004 | Faster          |         - |        0.00 |

#### Run 2

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V45 4.53GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 11.83 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4
  Job-IDGKZI : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

IterationCount=15  LaunchCount=2  WarmupCount=10  

```
| Method                              | Categories      | Mean         | Error        | StdDev       | Median       | Op/s         | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|------------------------------------ |---------------- |-------------:|-------------:|-------------:|-------------:|-------------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_Exists_ServerRead     | EXISTS hot      | 65,612.35 ns |   658.537 ns |   879.127 ns | 65,688.92 ns |     15,241.0 | 1.000 | Baseline        |    0.00 |     232 B |        1.00 |
| Respire_Exists_ServerRead           | EXISTS hot      | 62,991.18 ns |   898.264 ns | 1,316.663 ns | 62,921.14 ns |     15,875.2 | 0.960 | Same            |    0.02 |         - |        0.00 |
| Respire_Exists_ClientCacheHit       | EXISTS hot      |    189.87 ns |     2.383 ns |     3.341 ns |    188.42 ns |  5,266,777.2 | 0.003 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |              |              |              |              |       |                 |         |           |             |
| StackExchange_Get_ServerRead        | GET hot         | 68,142.47 ns | 1,060.204 ns | 1,520.513 ns | 67,730.13 ns |     14,675.1 | 1.000 | Baseline        |    0.00 |     464 B |        1.00 |
| Respire_Get_ServerRead              | GET hot         | 62,089.61 ns |   774.917 ns | 1,111.363 ns | 62,068.34 ns |     16,105.8 | 0.912 | Faster          |    0.03 |      64 B |        0.14 |
| Respire_Get_ClientCacheHit          | GET hot         |     92.86 ns |     0.291 ns |     0.408 ns |     92.89 ns | 10,769,257.0 | 0.001 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |              |              |              |              |       |                 |         |           |             |
| StackExchange_GetMissing_ServerRead | GET missing hot | 64,081.26 ns |   786.333 ns | 1,102.329 ns | 64,081.89 ns |     15,605.2 | 1.000 | Baseline        |    0.00 |     352 B |        1.00 |
| Respire_GetMissing_ServerRead       | GET missing hot | 62,159.06 ns |   828.540 ns | 1,161.498 ns | 62,168.82 ns |     16,087.8 | 0.970 | Same            |    0.02 |         - |        0.00 |
| Respire_GetMissing_ClientCacheHit   | GET missing hot |     92.03 ns |     0.760 ns |     1.090 ns |     92.19 ns | 10,866,222.0 | 0.001 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |              |              |              |              |       |                 |         |           |             |
| StackExchange_HGet_ServerRead       | HGET hot        | 67,171.87 ns |   637.985 ns |   914.980 ns | 67,161.78 ns |     14,887.2 | 1.000 | Baseline        |    0.00 |     480 B |        1.00 |
| Respire_HGet_ServerRead             | HGET hot        | 63,442.65 ns |   511.518 ns |   733.603 ns | 63,422.42 ns |     15,762.3 | 0.945 | Same            |    0.02 |      64 B |        0.13 |
| Respire_HGet_ClientCacheHit         | HGET hot        |    221.75 ns |     2.421 ns |     3.232 ns |    219.65 ns |  4,509,540.1 | 0.003 | Faster          |    0.00 |         - |        0.00 |

#### Run 3

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V74 3.69GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 11.81 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4
  Job-IDGKZI : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

IterationCount=15  LaunchCount=2  WarmupCount=10  

```
| Method                              | Categories      | Mean        | Error       | StdDev      | Median      | Op/s        | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|------------------------------------ |---------------- |------------:|------------:|------------:|------------:|------------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_Exists_ServerRead     | EXISTS hot      | 89,337.6 ns |   479.74 ns |   672.52 ns | 89,472.0 ns |    11,193.5 | 1.000 | Baseline        |    0.00 |     232 B |        1.00 |
| Respire_Exists_ServerRead           | EXISTS hot      | 83,494.4 ns |   495.94 ns |   678.85 ns | 83,405.7 ns |    11,976.8 | 0.935 | Faster          |    0.01 |         - |        0.00 |
| Respire_Exists_ClientCacheHit       | EXISTS hot      |    286.3 ns |     1.59 ns |     2.38 ns |    285.8 ns | 3,492,715.4 | 0.003 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |             |             |             |             |             |       |                 |         |           |             |
| StackExchange_Get_ServerRead        | GET hot         | 93,343.6 ns | 1,618.73 ns | 2,372.71 ns | 92,597.4 ns |    10,713.1 | 1.000 | Baseline        |    0.00 |     464 B |        1.00 |
| Respire_Get_ServerRead              | GET hot         | 83,684.4 ns |   555.20 ns |   796.26 ns | 83,554.0 ns |    11,949.7 | 0.897 | Faster          |    0.02 |      64 B |        0.14 |
| Respire_Get_ClientCacheHit          | GET hot         |    127.4 ns |     2.06 ns |     3.08 ns |    126.2 ns | 7,852,284.7 | 0.001 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |             |             |             |             |             |       |                 |         |           |             |
| StackExchange_GetMissing_ServerRead | GET missing hot | 90,771.2 ns |   494.49 ns |   693.21 ns | 90,952.1 ns |    11,016.7 | 1.000 | Baseline        |    0.00 |     352 B |        1.00 |
| Respire_GetMissing_ServerRead       | GET missing hot | 83,907.9 ns |   535.04 ns |   800.82 ns | 83,830.8 ns |    11,917.8 | 0.924 | Faster          |    0.01 |         - |        0.00 |
| Respire_GetMissing_ClientCacheHit   | GET missing hot |    129.0 ns |     3.10 ns |     4.63 ns |    129.5 ns | 7,749,984.1 | 0.001 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |             |             |             |             |             |       |                 |         |           |             |
| StackExchange_HGet_ServerRead       | HGET hot        | 95,168.1 ns |   600.00 ns |   879.47 ns | 95,045.1 ns |    10,507.7 | 1.000 | Baseline        |    0.00 |     480 B |        1.00 |
| Respire_HGet_ServerRead             | HGET hot        | 83,528.3 ns |   405.95 ns |   582.20 ns | 83,461.0 ns |    11,972.0 | 0.878 | Faster          |    0.01 |      64 B |        0.13 |
| Respire_HGet_ClientCacheHit         | HGET hot        |    336.4 ns |     4.86 ns |     6.97 ns |    332.4 ns | 2,972,924.9 | 0.004 | Faster          |    0.00 |         - |        0.00 |

### CommonOperationsBenchmarks

#### Run 1

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V74 3.69GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 11.82 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4
  Job-IDGKZI : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

IterationCount=15  LaunchCount=2  WarmupCount=10  

```
| Method                         | Categories           | Mean       | Error     | StdDev    | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------------- |--------------------- |-----------:|----------:|----------:|------:|---------------- |--------:|-------:|----------:|------------:|
| StackExchange_Exists           | EXISTS               |  89.646 μs | 0.4891 μs | 0.6857 μs |  1.00 | Baseline        |    0.00 |      - |     232 B |        1.00 |
| Respire_Exists                 | EXISTS               |  82.782 μs | 0.4458 μs | 0.6249 μs |  0.92 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Get              | GET                  |  92.071 μs | 0.8612 μs | 1.2623 μs |  1.00 | Baseline        |    0.00 |      - |     440 B |        1.00 |
| Respire_Get                    | GET                  |  83.156 μs | 0.2863 μs | 0.3821 μs |  0.90 | Faster          |    0.01 |      - |      48 B |        0.11 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_GetLong          | GET long             |  92.053 μs | 0.5761 μs | 0.8444 μs |  1.00 | Baseline        |    0.00 |      - |     352 B |        1.00 |
| Respire_GetLong                | GET long             |  83.087 μs | 0.4556 μs | 0.6534 μs |  0.90 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Get_SteadyState  | GET x100 sequential  |  90.323 μs | 0.7913 μs | 1.1349 μs |  1.00 | Baseline        |    0.00 |      - |     337 B |        1.00 |
| Respire_Get_SteadyState        | GET x100 sequential  |  83.066 μs | 0.8469 μs | 1.2413 μs |  0.92 | Faster          |    0.02 |      - |      49 B |        0.15 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Get_Pipelined    | GET x200 pipelined   |   1.623 μs | 0.0095 μs | 0.0136 μs |  1.00 | Baseline        |    0.00 | 0.0171 |     289 B |        1.00 |
| Respire_Get_Pipelined          | GET x200 pipelined   |   1.378 μs | 0.0082 μs | 0.0113 μs |  0.85 | Faster          |    0.01 | 0.0024 |      49 B |        0.17 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Get_Concurrent   | GET x50 concurrent   |   3.305 μs | 0.0173 μs | 0.0254 μs |  1.00 | Baseline        |    0.00 | 0.0146 |     290 B |        1.00 |
| Respire_Get_Concurrent         | GET x50 concurrent   |   3.136 μs | 0.0202 μs | 0.0302 μs |  0.95 | Same            |    0.01 |      - |      51 B |        0.18 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_HGet             | HGET                 |  93.143 μs | 0.5052 μs | 0.6916 μs |  1.00 | Baseline        |    0.00 |      - |     456 B |        1.00 |
| Respire_HGet                   | HGET                 |  82.932 μs | 0.4629 μs | 0.6489 μs |  0.89 | Faster          |    0.01 |      - |      48 B |        0.11 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_HSet             | HSET                 |  92.186 μs | 0.6585 μs | 0.9857 μs |  1.00 | Baseline        |    0.00 |      - |     264 B |        1.00 |
| Respire_HSet                   | HSET                 |  82.966 μs | 0.1896 μs | 0.2596 μs |  0.90 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Incr             | INCR                 |  89.633 μs | 0.6135 μs | 0.8799 μs |  1.00 | Baseline        |    0.00 |      - |     232 B |        1.00 |
| Respire_Incr                   | INCR                 |  83.221 μs | 0.3753 μs | 0.5382 μs |  0.93 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_LPushLPop        | LPUSH+LPOP           | 193.571 μs | 1.3314 μs | 1.9928 μs |  1.00 | Baseline        |    0.00 |      - |     696 B |        1.00 |
| Respire_LPushLPop              | LPUSH+LPOP           | 170.371 μs | 1.0753 μs | 1.5074 μs |  0.88 | Faster          |    0.01 |      - |     192 B |        0.28 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Ping             | PING                 |  87.447 μs | 0.4747 μs | 0.6808 μs |  1.00 | Baseline        |    0.00 |      - |     240 B |        1.00 |
| Respire_Ping                   | PING                 |  81.946 μs | 0.2789 μs | 0.3723 μs |  0.94 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Ping_SteadyState | PING x100 sequential |  87.197 μs | 0.6533 μs | 0.8942 μs |  1.00 | Baseline        |    0.00 |      - |     241 B |       1.000 |
| Respire_Ping_SteadyState       | PING x100 sequential |  81.990 μs | 0.3613 μs | 0.5065 μs |  0.94 | Faster          |    0.01 |      - |       1 B |       0.004 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_SAdd             | SADD                 |  91.979 μs | 0.6082 μs | 0.8914 μs |  1.00 | Baseline        |    0.00 |      - |     248 B |        1.00 |
| Respire_SAdd                   | SADD                 |  82.707 μs | 0.2445 μs | 0.3263 μs |  0.90 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Set_10KB         | SET 10KB             | 105.020 μs | 1.2378 μs | 1.7353 μs |  1.00 | Baseline        |    0.00 |      - |     248 B |        1.00 |
| Respire_Set_10KB               | SET 10KB             |  91.054 μs | 0.3367 μs | 0.4495 μs |  0.87 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Set_Small        | SET 13B              |  91.178 μs | 0.8231 μs | 1.2064 μs |  1.00 | Baseline        |    0.00 |      - |     248 B |        1.00 |
| Respire_Set_Small              | SET 13B              |  83.469 μs | 0.4232 μs | 0.5793 μs |  0.92 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Set_1KB          | SET 1KB              |  93.659 μs | 0.6193 μs | 0.9078 μs |  1.00 | Baseline        |    0.00 |      - |     248 B |        1.00 |
| Respire_Set_1KB                | SET 1KB              |  84.189 μs | 0.4150 μs | 0.5818 μs |  0.90 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Set_SteadyState  | SET x100 sequential  |  90.760 μs | 0.6691 μs | 0.9379 μs |  1.00 | Baseline        |    0.00 |      - |     249 B |       1.000 |
| Respire_Set_SteadyState        | SET x100 sequential  |  83.339 μs | 0.2473 μs | 0.3385 μs |  0.92 | Faster          |    0.01 |      - |       1 B |       0.004 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_SetDel           | SET+DEL              | 187.203 μs | 1.7421 μs | 2.6076 μs |  1.00 | Baseline        |    0.00 |      - |     584 B |        1.00 |
| Respire_SetDel                 | SET+DEL              | 168.316 μs | 0.8825 μs | 1.2372 μs |  0.90 | Faster          |    0.01 |      - |     136 B |        0.23 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_SIsMember        | SISMEMBER            |  91.783 μs | 0.7426 μs | 1.0884 μs |  1.00 | Baseline        |    0.00 |      - |     248 B |        1.00 |
| Respire_SIsMember              | SISMEMBER            |  82.769 μs | 0.2545 μs | 0.3397 μs |  0.90 | Faster          |    0.01 |      - |         - |        0.00 |

#### Run 2

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V45 4.53GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 11.83 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4
  Job-IDGKZI : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

IterationCount=15  LaunchCount=2  WarmupCount=10  

```
| Method                         | Categories           | Mean         | Error       | StdDev      | Median       | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------------------- |--------------------- |-------------:|------------:|------------:|-------------:|------:|---------------- |--------:|-------:|-------:|----------:|------------:|
| StackExchange_Exists           | EXISTS               |  64,006.2 ns |   691.27 ns |   991.40 ns |  63,838.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_Exists                 | EXISTS               |  61,708.7 ns |   536.87 ns |   786.94 ns |  61,848.2 ns |  0.96 | Same            |    0.02 |      - |      - |         - |        0.00 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Get              | GET                  |  65,331.7 ns |   655.29 ns |   939.80 ns |  65,078.3 ns |  1.00 | Baseline        |    0.00 |      - |      - |     440 B |        1.00 |
| Respire_Get                    | GET                  |  61,867.4 ns |   675.97 ns |   947.61 ns |  61,736.7 ns |  0.95 | Same            |    0.02 |      - |      - |      48 B |        0.11 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_GetLong          | GET long             |  64,719.5 ns |   625.87 ns |   897.60 ns |  64,728.7 ns |  1.00 | Baseline        |    0.00 |      - |      - |     352 B |        1.00 |
| Respire_GetLong                | GET long             |  62,333.0 ns |   474.83 ns |   710.70 ns |  62,404.8 ns |  0.96 | Same            |    0.02 |      - |      - |         - |        0.00 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Get_SteadyState  | GET x100 sequential  |  66,119.7 ns |   451.54 ns |   647.58 ns |  66,144.3 ns |  1.00 | Baseline        |    0.00 |      - |      - |     337 B |        1.00 |
| Respire_Get_SteadyState        | GET x100 sequential  |  63,324.3 ns |   907.46 ns | 1,272.13 ns |  63,418.5 ns |  0.96 | Same            |    0.02 |      - |      - |      49 B |        0.15 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Get_Pipelined    | GET x200 pipelined   |   1,153.4 ns |     6.18 ns |     8.67 ns |   1,154.0 ns |  1.00 | Baseline        |    0.00 | 0.0171 | 0.0012 |     289 B |        1.00 |
| Respire_Get_Pipelined          | GET x200 pipelined   |     989.2 ns |     5.13 ns |     7.52 ns |     988.4 ns |  0.86 | Faster          |    0.01 | 0.0024 |      - |      49 B |        0.17 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Get_Concurrent   | GET x50 concurrent   |   2,325.9 ns |    10.83 ns |    15.18 ns |   2,321.8 ns |  1.00 | Baseline        |    0.00 | 0.0171 |      - |     290 B |        1.00 |
| Respire_Get_Concurrent         | GET x50 concurrent   |   2,450.6 ns |    27.05 ns |    40.49 ns |   2,448.8 ns |  1.05 | Same            |    0.02 | 0.0024 |      - |      51 B |        0.18 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_HGet             | HGET                 |  65,741.2 ns |   771.72 ns | 1,106.78 ns |  66,070.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     456 B |        1.00 |
| Respire_HGet                   | HGET                 |  62,255.4 ns |   439.46 ns |   644.16 ns |  62,122.3 ns |  0.95 | Same            |    0.02 |      - |      - |      48 B |        0.11 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_HSet             | HSET                 |  65,558.9 ns |   849.33 ns | 1,218.09 ns |  65,176.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     264 B |        1.00 |
| Respire_HSet                   | HSET                 |  62,931.9 ns |   382.73 ns |   548.90 ns |  62,874.4 ns |  0.96 | Same            |    0.02 |      - |      - |         - |        0.00 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Incr             | INCR                 |  65,062.6 ns |   623.26 ns |   913.56 ns |  64,906.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_Incr                   | INCR                 |  62,022.0 ns |   445.70 ns |   653.29 ns |  61,892.0 ns |  0.95 | Same            |    0.02 |      - |      - |         - |        0.00 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_LPushLPop        | LPUSH+LPOP           | 132,720.3 ns | 1,709.54 ns | 2,505.82 ns | 133,221.6 ns |  1.00 | Baseline        |    0.00 |      - |      - |     696 B |        1.00 |
| Respire_LPushLPop              | LPUSH+LPOP           | 125,585.2 ns |   788.06 ns | 1,155.13 ns | 125,578.6 ns |  0.95 | Same            |    0.02 |      - |      - |     192 B |        0.28 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Ping             | PING                 |  64,468.5 ns |   488.63 ns |   684.99 ns |  64,425.4 ns |  1.00 | Baseline        |    0.00 |      - |      - |     246 B |        1.00 |
| Respire_Ping                   | PING                 |  63,135.4 ns | 1,708.48 ns | 2,504.27 ns |  64,707.9 ns |  0.98 | Same            |    0.04 |      - |      - |         - |        0.00 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Ping_SteadyState | PING x100 sequential |  64,703.9 ns |   736.77 ns | 1,102.77 ns |  64,656.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     241 B |       1.000 |
| Respire_Ping_SteadyState       | PING x100 sequential |  62,292.6 ns |   816.78 ns | 1,197.22 ns |  62,239.8 ns |  0.96 | Same            |    0.02 |      - |      - |       1 B |       0.004 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_SAdd             | SADD                 |  64,861.3 ns |   548.43 ns |   786.55 ns |  64,690.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_SAdd                   | SADD                 |  62,229.5 ns |   592.57 ns |   849.85 ns |  62,256.0 ns |  0.96 | Same            |    0.02 |      - |      - |         - |        0.00 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Set_10KB         | SET 10KB             |  71,718.3 ns |   325.58 ns |   456.42 ns |  71,791.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_Set_10KB               | SET 10KB             |  66,629.1 ns |   828.25 ns | 1,187.85 ns |  66,680.5 ns |  0.93 | Faster          |    0.02 |      - |      - |         - |        0.00 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Set_Small        | SET 13B              |  65,965.7 ns |   686.89 ns |   985.11 ns |  65,893.1 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_Set_Small              | SET 13B              |  62,013.8 ns |   562.07 ns |   769.37 ns |  62,085.4 ns |  0.94 | Same            |    0.02 |      - |      - |         - |        0.00 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Set_1KB          | SET 1KB              |  66,492.2 ns |   832.78 ns | 1,220.68 ns |  66,724.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_Set_1KB                | SET 1KB              |  63,473.5 ns |   753.68 ns | 1,128.07 ns |  63,255.0 ns |  0.95 | Same            |    0.02 |      - |      - |         - |        0.00 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_Set_SteadyState  | SET x100 sequential  |  67,115.6 ns |   517.83 ns |   759.02 ns |  67,004.6 ns |  1.00 | Baseline        |    0.00 |      - |      - |     249 B |       1.000 |
| Respire_Set_SteadyState        | SET x100 sequential  |  62,083.9 ns |   410.20 ns |   601.27 ns |  62,055.2 ns |  0.93 | Faster          |    0.01 |      - |      - |       1 B |       0.004 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_SetDel           | SET+DEL              | 129,098.9 ns |   793.42 ns | 1,112.26 ns | 128,985.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     584 B |        1.00 |
| Respire_SetDel                 | SET+DEL              | 125,051.2 ns | 1,339.41 ns | 1,963.30 ns | 124,772.3 ns |  0.97 | Same            |    0.02 |      - |      - |     136 B |        0.23 |
|                                |                      |              |             |             |              |       |                 |         |        |        |           |             |
| StackExchange_SIsMember        | SISMEMBER            |  64,458.1 ns |   570.91 ns |   818.79 ns |  64,313.2 ns |  1.00 | Baseline        |    0.00 |      - |      - |     248 B |        1.00 |
| Respire_SIsMember              | SISMEMBER            |  62,122.7 ns |   612.19 ns |   858.20 ns |  61,912.0 ns |  0.96 | Same            |    0.02 |      - |      - |         - |        0.00 |

#### Run 3

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V74 3.69GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 11.81 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4
  Job-IDGKZI : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

IterationCount=15  LaunchCount=2  WarmupCount=10  

```
| Method                         | Categories           | Mean       | Error     | StdDev    | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------------- |--------------------- |-----------:|----------:|----------:|------:|---------------- |--------:|-------:|----------:|------------:|
| StackExchange_Exists           | EXISTS               |  88.647 μs | 0.5127 μs | 0.7515 μs |  1.00 | Baseline        |    0.00 |      - |     232 B |        1.00 |
| Respire_Exists                 | EXISTS               |  82.993 μs | 0.4580 μs | 0.6713 μs |  0.94 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Get              | GET                  |  91.606 μs | 0.6370 μs | 0.9136 μs |  1.00 | Baseline        |    0.00 |      - |     440 B |        1.00 |
| Respire_Get                    | GET                  |  82.720 μs | 0.3032 μs | 0.4348 μs |  0.90 | Faster          |    0.01 |      - |      48 B |        0.11 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_GetLong          | GET long             |  90.376 μs | 0.5325 μs | 0.7638 μs |  1.00 | Baseline        |    0.00 |      - |     352 B |        1.00 |
| Respire_GetLong                | GET long             |  83.148 μs | 0.3336 μs | 0.4677 μs |  0.92 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Get_SteadyState  | GET x100 sequential  |  90.300 μs | 0.6099 μs | 0.8940 μs |  1.00 | Baseline        |    0.00 |      - |     337 B |        1.00 |
| Respire_Get_SteadyState        | GET x100 sequential  |  82.935 μs | 0.3602 μs | 0.5049 μs |  0.92 | Faster          |    0.01 |      - |      49 B |        0.15 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Get_Pipelined    | GET x200 pipelined   |   1.595 μs | 0.0068 μs | 0.0093 μs |  1.00 | Baseline        |    0.00 | 0.0171 |     289 B |        1.00 |
| Respire_Get_Pipelined          | GET x200 pipelined   |   1.361 μs | 0.0064 μs | 0.0088 μs |  0.85 | Faster          |    0.01 | 0.0024 |      49 B |        0.17 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Get_Concurrent   | GET x50 concurrent   |   3.266 μs | 0.0136 μs | 0.0195 μs |  1.00 | Baseline        |    0.00 | 0.0146 |     290 B |        1.00 |
| Respire_Get_Concurrent         | GET x50 concurrent   |   3.118 μs | 0.0134 μs | 0.0192 μs |  0.95 | Same            |    0.01 |      - |      51 B |        0.18 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_HGet             | HGET                 |  94.663 μs | 1.7701 μs | 2.6495 μs |  1.00 | Baseline        |    0.00 |      - |     456 B |        1.00 |
| Respire_HGet                   | HGET                 |  83.157 μs | 0.3834 μs | 0.5499 μs |  0.88 | Faster          |    0.02 |      - |      48 B |        0.11 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_HSet             | HSET                 |  91.708 μs | 0.5525 μs | 0.8270 μs |  1.00 | Baseline        |    0.00 |      - |     264 B |        1.00 |
| Respire_HSet                   | HSET                 |  83.249 μs | 0.2145 μs | 0.2936 μs |  0.91 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Incr             | INCR                 |  89.802 μs | 0.6355 μs | 0.9114 μs |  1.00 | Baseline        |    0.00 |      - |     232 B |        1.00 |
| Respire_Incr                   | INCR                 |  83.580 μs | 0.6675 μs | 0.9358 μs |  0.93 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_LPushLPop        | LPUSH+LPOP           | 190.504 μs | 0.9600 μs | 1.3458 μs |  1.00 | Baseline        |    0.00 |      - |     696 B |        1.00 |
| Respire_LPushLPop              | LPUSH+LPOP           | 170.112 μs | 2.4045 μs | 3.4484 μs |  0.89 | Faster          |    0.02 |      - |     192 B |        0.28 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Ping             | PING                 |  87.445 μs | 0.6907 μs | 1.0338 μs |  1.00 | Baseline        |    0.00 |      - |     240 B |        1.00 |
| Respire_Ping                   | PING                 |  81.798 μs | 0.2129 μs | 0.2914 μs |  0.94 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Ping_SteadyState | PING x100 sequential |  87.195 μs | 0.6711 μs | 0.9837 μs |  1.00 | Baseline        |    0.00 |      - |     241 B |       1.000 |
| Respire_Ping_SteadyState       | PING x100 sequential |  81.888 μs | 0.4569 μs | 0.6405 μs |  0.94 | Faster          |    0.01 |      - |       1 B |       0.004 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_SAdd             | SADD                 |  89.695 μs | 0.7450 μs | 1.1151 μs |  1.00 | Baseline        |    0.00 |      - |     248 B |        1.00 |
| Respire_SAdd                   | SADD                 |  83.003 μs | 0.2104 μs | 0.2809 μs |  0.93 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Set_10KB         | SET 10KB             | 104.392 μs | 1.2858 μs | 1.8847 μs |  1.00 | Baseline        |    0.00 |      - |     248 B |        1.00 |
| Respire_Set_10KB               | SET 10KB             |  91.812 μs | 0.5973 μs | 0.8566 μs |  0.88 | Faster          |    0.02 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Set_Small        | SET 13B              |  91.126 μs | 0.6893 μs | 0.9886 μs |  1.00 | Baseline        |    0.00 |      - |     248 B |        1.00 |
| Respire_Set_Small              | SET 13B              |  83.634 μs | 0.3374 μs | 0.4619 μs |  0.92 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Set_1KB          | SET 1KB              |  92.811 μs | 0.7163 μs | 1.0722 μs |  1.00 | Baseline        |    0.00 |      - |     248 B |        1.00 |
| Respire_Set_1KB                | SET 1KB              |  83.737 μs | 0.2284 μs | 0.3126 μs |  0.90 | Faster          |    0.01 |      - |         - |        0.00 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_Set_SteadyState  | SET x100 sequential  |  89.608 μs | 0.5477 μs | 0.7854 μs |  1.00 | Baseline        |    0.00 |      - |     249 B |       1.000 |
| Respire_Set_SteadyState        | SET x100 sequential  |  83.075 μs | 0.2796 μs | 0.3827 μs |  0.93 | Faster          |    0.01 |      - |       1 B |       0.004 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_SetDel           | SET+DEL              | 187.039 μs | 1.4266 μs | 2.1353 μs |  1.00 | Baseline        |    0.00 |      - |     584 B |        1.00 |
| Respire_SetDel                 | SET+DEL              | 166.646 μs | 1.2559 μs | 1.8011 μs |  0.89 | Faster          |    0.01 |      - |     136 B |        0.23 |
|                                |                      |            |           |           |       |                 |         |        |           |             |
| StackExchange_SIsMember        | SISMEMBER            |  90.006 μs | 0.5093 μs | 0.7304 μs |  1.00 | Baseline        |    0.00 |      - |     248 B |        1.00 |
| Respire_SIsMember              | SISMEMBER            |  83.096 μs | 0.2804 μs | 0.3930 μs |  0.92 | Faster          |    0.01 |      - |         - |        0.00 |

### PubSubComparisonBenchmarks

#### Run 1

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V74 3.69GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 11.82 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4
  Job-IDGKZI : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

IterationCount=15  LaunchCount=2  WarmupCount=10  

```
| Method                          | Mean     | Error   | StdDev  | Ratio | MannWhitney(5%) | Allocated | Alloc Ratio |
|-------------------------------- |---------:|--------:|--------:|------:|---------------- |----------:|------------:|
| StackExchange_PublishAndConsume | 115.0 μs | 0.51 μs | 0.70 μs |  1.00 | Baseline        |     608 B |        1.00 |
| Respire_PublishAndConsume       | 112.5 μs | 0.82 μs | 1.14 μs |  0.98 | Same            |     336 B |        0.55 |

#### Run 2

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V45 4.53GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 11.83 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4
  Job-IDGKZI : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

IterationCount=15  LaunchCount=2  WarmupCount=10  

```
| Method                          | Mean     | Error    | StdDev   | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|-------------------------------- |---------:|---------:|---------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_PublishAndConsume | 90.14 μs | 0.600 μs | 0.879 μs |  1.00 | Baseline        |    0.00 |     608 B |        1.00 |
| Respire_PublishAndConsume       | 90.69 μs | 1.324 μs | 1.900 μs |  1.01 | Same            |    0.02 |     336 B |        0.55 |

#### Run 3

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 26.04.1 LTS (Resolute Raccoon)
AMD EPYC 9V74 3.69GHz, 1 CPU, 4 logical and 2 physical cores
Memory: 15.61 GB Total, 11.81 GB Available
.NET SDK 11.0.100
  [Host]     : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4
  Job-IDGKZI : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

IterationCount=15  LaunchCount=2  WarmupCount=10  

```
| Method                          | Mean     | Error   | StdDev  | Ratio | MannWhitney(5%) | Allocated | Alloc Ratio |
|-------------------------------- |---------:|--------:|--------:|------:|---------------- |----------:|------------:|
| StackExchange_PublishAndConsume | 114.8 μs | 0.41 μs | 0.60 μs |  1.00 | Baseline        |     608 B |        1.00 |
| Respire_PublishAndConsume       | 114.0 μs | 0.40 μs | 0.57 μs |  0.99 | Same            |     336 B |        0.55 |

## Reading the results

These runs use shared Linux machines and a local Redis container, so expect some variation between runs. Before making an important decision, measure with your own payload sizes, concurrency, Redis deployment, and network.

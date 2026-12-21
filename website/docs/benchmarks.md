---
title: Benchmarks
description: Latest automated Respire and StackExchange.Redis benchmark results.
---

import ComparisonBarChart from '@site/src/components/ComparisonBarChart';

# Benchmarks

:::info Automated results
Generated 2026-12-21 01:09 UTC from commit `3219c89ecff8`. These results are refreshed weekly.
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
  data={[{"label":"GET hit","other":153.03,"respire":83.72},{"label":"GET missing hit","other":115.94,"respire":85.47}]}
/>

StackExchange.Redis values here are ordinary server reads, with its client cache off. Respire server reads are included for a like-for-like uncached comparison.

<ComparisonBarChart
  title="Client-cache hit time — net11.0"
  description="StackExchange.Redis and Respire server reads vs Respire client-cache hit. Shorter bars are faster."
  format="duration-ns"
  respireLabel="Respire cache hit"
  scale="group"
  showRatio
  data={[{"label":"EXISTS hot","other":27108.53,"respire":110.92,"respireServer":22025.14},{"label":"GET hot","other":26787.61,"respire":87.74,"respireServer":21296.4},{"label":"GET missing hot","other":25909.04,"respire":87.04,"respireServer":22880.65},{"label":"HGET hot","other":26569.61,"respire":136.05,"respireServer":21605.54}]}
/>

<ComparisonBarChart
  title="Selected operation time — net11.0"
  description="Mean time. Shorter bars are faster."
  format="duration-ns"
  scale="group"
  showRatio
  data={[{"label":"GET","other":26802.9,"respire":21704.3},{"label":"GET x200 auto-pipelined","other":1313.3,"respire":749.5},{"label":"GET x200 batch","other":1459.8,"respire":638.2},{"label":"GET x50 concurrent","other":2105.0,"respire":1427.4},{"label":"HGET","other":27466.1,"respire":24338.6},{"label":"HSET","other":26342.0,"respire":21265.2},{"label":"LPUSH+LPOP","other":53205.1,"respire":42725.0},{"label":"SET 1KB","other":27387.0,"respire":21974.7}]}
/>

## net11.0

### ClientCacheComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.23 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                           | Missing | Mean      | Error    | StdDev   | Ratio | MannWhitney(5%) | Gen0   | Allocated | Alloc Ratio |
|--------------------------------- |-------- |----------:|---------:|---------:|------:|---------------- |-------:|----------:|------------:|
| **StackExchange_Get_ClientCacheHit** | **False**   | **153.03 ns** | **1.965 ns** | **1.838 ns** |  **1.00** | **Baseline**        | **0.0067** |     **112 B** |        **1.00** |
| Respire_Get_ClientCacheHit       | False   |  83.72 ns | 0.490 ns | 0.458 ns |  0.55 | Faster          |      - |         - |        0.00 |
|                                  |         |           |          |          |       |                 |        |           |             |
| **StackExchange_Get_ClientCacheHit** | **True**    | **115.94 ns** | **1.126 ns** | **1.053 ns** |  **1.00** | **Baseline**        |      **-** |         **-** |          **NA** |
| Respire_Get_ClientCacheHit       | True    |  85.47 ns | 0.755 ns | 0.706 ns |  0.74 | Faster          |      - |         - |          NA |

### ClientSideCachingBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.23 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                              | Categories      | Mean         | Error      | StdDev       | Median       | Op/s         | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|------------------------------------ |---------------- |-------------:|-----------:|-------------:|-------------:|-------------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_Exists_ServerRead     | EXISTS hot      | 27,108.53 ns | 541.254 ns | 1,029.792 ns | 27,192.89 ns |     36,888.8 | 1.000 | Baseline        |    0.00 |     112 B |        1.00 |
| Respire_Exists_ServerRead           | EXISTS hot      | 22,025.14 ns | 790.238 ns | 2,330.034 ns | 20,948.09 ns |     45,402.7 | 0.814 | Faster          |    0.09 |         - |        0.00 |
| Respire_Exists_ClientCacheHit       | EXISTS hot      |    110.92 ns |   0.547 ns |     0.485 ns |    110.93 ns |  9,015,299.6 | 0.004 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |              |              |              |       |                 |         |           |             |
| StackExchange_Get_ServerRead        | GET hot         | 26,787.61 ns | 529.819 ns | 1,174.043 ns | 26,696.85 ns |     37,330.7 | 1.000 | Baseline        |    0.00 |     344 B |        1.00 |
| Respire_Get_ServerRead              | GET hot         | 21,296.40 ns | 424.932 ns | 1,001.615 ns | 21,256.52 ns |     46,956.3 | 0.796 | Faster          |    0.05 |     192 B |        0.56 |
| Respire_Get_ClientCacheHit          | GET hot         |     87.74 ns |   0.142 ns |     0.133 ns |     87.73 ns | 11,397,450.6 | 0.003 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |              |              |              |       |                 |         |           |             |
| StackExchange_GetMissing_ServerRead | GET missing hot | 25,909.04 ns | 513.501 ns |   885.764 ns | 25,837.30 ns |     38,596.6 | 1.000 | Baseline        |    0.00 |     232 B |        1.00 |
| Respire_GetMissing_ServerRead       | GET missing hot | 22,880.65 ns | 702.552 ns | 2,071.489 ns | 24,354.77 ns |     43,705.1 | 0.884 | Same            |    0.08 |     128 B |        0.55 |
| Respire_GetMissing_ClientCacheHit   | GET missing hot |     87.04 ns |   0.435 ns |     0.407 ns |     86.91 ns | 11,488,655.9 | 0.003 | Faster          |    0.00 |         - |        0.00 |
|                                     |                 |              |            |              |              |              |       |                 |         |           |             |
| StackExchange_HGet_ServerRead       | HGET hot        | 26,569.61 ns | 515.999 ns |   529.893 ns | 26,734.06 ns |     37,637.0 | 1.000 | Baseline        |    0.00 |     344 B |        1.00 |
| Respire_HGet_ServerRead             | HGET hot        | 21,605.54 ns | 431.768 ns | 1,159.916 ns | 21,727.02 ns |     46,284.4 | 0.813 | Faster          |    0.05 |     194 B |        0.56 |
| Respire_HGet_ClientCacheHit         | HGET hot        |    136.05 ns |   0.321 ns |     0.284 ns |    136.10 ns |  7,350,166.5 | 0.005 | Faster          |    0.00 |         - |        0.00 |

### CommonOperationsBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.23 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                                     | Categories              | Mean        | Error       | StdDev      | Median      | Ratio | MannWhitney(5%) | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|------------------------------------------- |------------------------ |------------:|------------:|------------:|------------:|------:|---------------- |--------:|-------:|-------:|----------:|------------:|
| StackExchange_Exists                       | EXISTS                  | 25,239.8 ns |   461.58 ns |   431.76 ns | 25,286.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Exists                             | EXISTS                  | 21,598.2 ns |   514.58 ns | 1,509.17 ns | 21,326.4 ns |  0.86 | Faster          |    0.06 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get                          | GET                     | 26,802.9 ns |   414.72 ns |   387.93 ns | 26,824.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     320 B |        1.00 |
| Respire_Get                                | GET                     | 21,704.3 ns |   519.67 ns | 1,515.89 ns | 21,358.2 ns |  0.81 | Faster          |    0.06 |      - |      - |     176 B |        0.55 |
| StackExchange_Get_ValueTaskApi             | GET                     | 26,064.9 ns |   519.98 ns |   577.95 ns | 26,201.9 ns |  0.97 | Same            |    0.03 |      - |      - |     264 B |        0.82 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_GetLong                      | GET long                | 25,958.2 ns |   503.74 ns |   706.17 ns | 25,959.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     232 B |        1.00 |
| Respire_GetLong                            | GET long                | 22,247.2 ns |   644.73 ns | 1,900.99 ns | 22,229.9 ns |  0.86 | Faster          |    0.08 |      - |      - |     128 B |        0.55 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_SteadyState              | GET x100 sequential     | 25,337.5 ns |   230.74 ns |   192.68 ns | 25,289.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     209 B |        1.00 |
| Respire_Get_SteadyState                    | GET x100 sequential     | 20,964.7 ns |   675.36 ns | 1,991.31 ns | 20,311.4 ns |  0.83 | Faster          |    0.08 |      - |      - |      49 B |        0.23 |
| StackExchange_Get_SteadyState_ValueTaskApi | GET x100 sequential     | 25,842.4 ns |   495.83 ns |   695.08 ns | 25,821.6 ns |  1.02 | Same            |    0.03 |      - |      - |     129 B |        0.62 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Pipelined                | GET x200 auto-pipelined |  1,313.3 ns |    26.24 ns |    39.28 ns |  1,313.1 ns |  1.00 | Baseline        |    0.00 | 0.0269 | 0.0073 |     469 B |        1.00 |
| Respire_Get_Pipelined                      | GET x200 auto-pipelined |    749.5 ns |    14.83 ns |    36.38 ns |    765.6 ns |  0.57 | Faster          |    0.03 | 0.0024 |      - |      49 B |        0.10 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Batch                    | GET x200 batch          |  1,459.8 ns |    63.85 ns |   188.26 ns |  1,514.4 ns |  1.00 | Baseline        |    0.00 | 0.0269 | 0.0073 |     465 B |        1.00 |
| Respire_Get_Batch                          | GET x200 batch          |    638.2 ns |    24.20 ns |    71.34 ns |    649.2 ns |  0.45 | Faster          |    0.09 | 0.0061 |      - |     114 B |        0.25 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Get_Concurrent               | GET x50 concurrent      |  2,105.0 ns |    42.09 ns |   103.24 ns |  2,147.3 ns |  1.00 | Baseline        |    0.00 | 0.0171 | 0.0049 |     307 B |        1.00 |
| Respire_Get_Concurrent                     | GET x50 concurrent      |  1,427.4 ns |    28.30 ns |    68.36 ns |  1,442.0 ns |  0.68 | Faster          |    0.05 | 0.0024 |      - |      50 B |        0.16 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_HGet                         | HGET                    | 27,466.1 ns |   100.27 ns |    93.79 ns | 27,486.8 ns |  1.00 | Baseline        |    0.00 |      - |      - |     320 B |        1.00 |
| Respire_HGet                               | HGET                    | 24,338.6 ns |   211.65 ns |   197.98 ns | 24,369.0 ns |  0.89 | Faster          |    0.01 |      - |      - |     176 B |        0.55 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_HSet                         | HSET                    | 26,342.0 ns |   514.04 ns |   926.92 ns | 26,467.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_HSet                               | HSET                    | 21,265.2 ns |   595.05 ns | 1,754.50 ns | 20,978.5 ns |  0.81 | Faster          |    0.07 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Incr                         | INCR                    | 26,182.9 ns |   520.79 ns | 1,257.76 ns | 26,716.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Incr                               | INCR                    | 22,745.9 ns |   623.61 ns | 1,838.73 ns | 23,462.2 ns |  0.87 | Faster          |    0.08 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_LPushLPop                    | LPUSH+LPOP              | 53,205.1 ns | 1,046.76 ns | 1,285.52 ns | 53,501.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     438 B |        1.00 |
| Respire_LPushLPop                          | LPUSH+LPOP              | 42,725.0 ns | 1,320.60 ns | 3,893.81 ns | 41,523.7 ns |  0.80 | Faster          |    0.08 |      - |      - |     192 B |        0.44 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Ping                         | PING                    | 25,535.1 ns |   505.91 ns |   725.57 ns | 25,579.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     136 B |        1.00 |
| Respire_Ping                               | PING                    | 20,769.0 ns |   411.77 ns | 1,062.92 ns | 20,842.5 ns |  0.81 | Faster          |    0.05 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Ping_SteadyState             | PING x100 sequential    | 26,015.4 ns |   250.02 ns |   208.77 ns | 26,016.3 ns |  1.00 | Baseline        |    0.00 |      - |      - |     137 B |       1.000 |
| Respire_Ping_SteadyState                   | PING x100 sequential    | 21,995.4 ns |   771.97 ns | 2,276.18 ns | 22,224.0 ns |  0.85 | Same            |    0.09 |      - |      - |       1 B |       0.007 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_SAdd                         | SADD                    | 26,173.0 ns |   519.71 ns | 1,413.90 ns | 25,884.7 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_SAdd                               | SADD                    | 21,723.3 ns |   621.32 ns | 1,831.98 ns | 21,570.2 ns |  0.83 | Faster          |    0.08 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_10KB                     | SET 10KB                | 30,230.6 ns |   589.92 ns |   579.38 ns | 30,272.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_10KB                           | SET 10KB                | 22,569.7 ns |   449.62 ns | 1,245.90 ns | 22,495.4 ns |  0.75 | Faster          |    0.04 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_Small                    | SET 13B                 | 25,663.5 ns |   507.59 ns |   660.01 ns | 25,729.3 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_Small                          | SET 13B                 | 21,502.1 ns |   712.19 ns | 2,099.90 ns | 21,034.9 ns |  0.84 | Faster          |    0.08 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_1KB                      | SET 1KB                 | 27,387.0 ns |   546.44 ns | 1,429.94 ns | 27,540.0 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_Set_1KB                            | SET 1KB                 | 21,974.7 ns |   434.01 ns | 1,072.77 ns | 22,132.8 ns |  0.80 | Faster          |    0.06 |      - |      - |         - |        0.00 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_Set_SteadyState              | SET x100 sequential     | 26,188.0 ns |   521.76 ns |   871.74 ns | 26,181.5 ns |  1.00 | Baseline        |    0.00 |      - |      - |     113 B |       1.000 |
| Respire_Set_SteadyState                    | SET x100 sequential     | 21,736.4 ns |   682.12 ns | 2,011.23 ns | 21,256.1 ns |  0.83 | Faster          |    0.08 |      - |      - |       1 B |       0.009 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_SetDel                       | SET+DEL                 | 54,065.7 ns | 1,076.66 ns | 1,611.50 ns | 54,737.9 ns |  1.00 | Baseline        |    0.00 |      - |      - |     328 B |        1.00 |
| Respire_SetDel                             | SET+DEL                 | 43,448.3 ns | 1,479.60 ns | 4,362.63 ns | 42,255.5 ns |  0.80 | Faster          |    0.08 |      - |      - |     136 B |        0.41 |
|                                            |                         |             |             |             |             |       |                 |         |        |        |           |             |
| StackExchange_SIsMember                    | SISMEMBER               | 26,832.8 ns |   535.98 ns | 1,106.89 ns | 27,228.3 ns |  1.00 | Baseline        |    0.00 |      - |      - |     112 B |        1.00 |
| Respire_SIsMember                          | SISMEMBER               | 19,974.0 ns |   396.21 ns | 1,064.39 ns | 19,635.4 ns |  0.75 | Faster          |    0.05 |      - |      - |         - |        0.00 |

### PubSubComparisonBenchmarks

```

BenchmarkDotNet v0.16.0-preview.2, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 7950X3D 4.19GHz, 1 CPU, 8 logical and 4 physical cores
Memory: 31.34 GB Total, 27.23 GB Available
.NET SDK 11.0.101
  [Host]     : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4
  DefaultJob : .NET 11.0.1 (11.0.1, 11.0.126.57004), X64 RyuJIT x86-64-v4


```
| Method                          | Mean     | Error    | StdDev   | Median   | Ratio | MannWhitney(5%) | RatioSD | Allocated | Alloc Ratio |
|-------------------------------- |---------:|---------:|---------:|---------:|------:|---------------- |--------:|----------:|------------:|
| StackExchange_PublishAndConsume | 36.26 μs | 0.713 μs | 0.793 μs | 36.33 μs |  1.00 | Baseline        |    0.00 |     603 B |        1.00 |
| Respire_PublishAndConsume       | 32.50 μs | 0.648 μs | 1.880 μs | 33.15 μs |  0.90 | Faster          |    0.06 |     248 B |        0.41 |

## Reading the results

These runs use shared Linux machines and a local Redis container, so expect some variation between runs. Before making an important decision, measure with your own payload sizes, concurrency, Redis deployment, and network.

---
title: Stress tests
description: Sustained throughput, latency, CPU and allocation for Respire and StackExchange.Redis under concurrent load.
---

import {
  StressBarChart,
  StressEnvironment,
  StressSetup,
  StressSummary,
  StressTable,
  StressTimeline,
  StressWorkloads,
} from '@site/src/components/StressTests';

# Stress tests

The stress tests show how Respire and StackExchange.Redis hold up under constant concurrent
load. <StressSetup />. For the cost of individual commands, see [Benchmarks](./benchmarks).

The results are refreshed weekly. These ranges show Respire relative to StackExchange.Redis
(1.00×) across all the workloads:

<StressSummary />

## Throughput

<StressBarChart
  metric="opsPerSecond"
  title="Sustained throughput"
  description="Average operations per second. Longer bars are better."
  format="integer"
/>

## Steadiness

A short benchmark can miss throughput that sags as a run goes on. These charts show each
workload from start to finish.

<StressTimeline />

## Latency

99% of operations finished within this time. It is measured while the client is fully loaded,
so it includes time spent waiting behind other callers.

<StressBarChart
  metric="p99Ns"
  title="p99 latency"
  description="Time per operation. Shorter bars are better."
  format="duration-ns"
/>

## CPU and memory

CPU time and allocation decide how much of your application's capacity the client uses.

<StressBarChart
  metric="cpuNs"
  title="CPU time per operation"
  description="Client process CPU time, across all threads. Shorter bars are better."
  format="duration-ns"
/>

<StressBarChart
  metric="allocatedBytes"
  title="Allocation per operation"
  description="Managed memory allocated by the client process. Shorter bars are better."
  format="bytes"
/>

Both figures include a small overhead from the test program itself, which is the same for both
clients. GET workloads also include the returned string.

## Throughput and latency figures

<StressTable />

## Workloads

<StressWorkloads />

## Test setup

<StressEnvironment />

Both clients run the same code, one after the other, on the same machine. Compare the two
clients within a run rather than absolute numbers between runs, because the hardware can change
from week to week.

Redis runs next to the client, so these results leave out network latency, TLS, Cluster and
Sentinel. Your payload sizes and concurrency matter too, so
[measure your own workload](./performance#measure-your-workload) before you tune.

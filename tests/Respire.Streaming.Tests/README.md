# Running streaming tests

This executable uses Docker/Testcontainers Redis. Run it from the repository root.
Both `net10.0` and `net11.0` use the same test concurrency policy.

## Concurrency policy

Streaming tests run at most two cases per process. Hosted workers
share CPU and Redis time even when each test has its own database. The
[fixed-limit comparison](https://github.com/thomhurst/Respire/issues/1938)
found 13 timeouts with unrestricted concurrency and none with two cases at a time.
Adaptive parallelism respects this ceiling. A test can still run multiple workers.

Tests that install unfiltered activity or meter listeners use unkeyed
`[NotInParallel]`, so they run alone. Metric-only worker telemetry tests that filter
by their own worker name share a keyed `[NotInParallel]`. Every other test uses an
isolated database or its own fake server or container.

## Local regression selection

Build first, then run the regression selection using the repository's resource
guard:

```powershell
& scripts/Invoke-AgentDotNet.ps1 -SingleNode -DotNetArguments @(
    'build', 'tests/Respire.Streaming.Tests/Respire.Streaming.Tests.csproj',
    '-c', 'Release', '-f', 'net11.0')

& scripts/Invoke-AgentDotNet.ps1 -SingleNode -DotNetArguments @(
    'test', '--project', 'tests/Respire.Streaming.Tests/Respire.Streaming.Tests.csproj',
    '-c', 'Release', '-f', 'net11.0', '--no-build', '--treenode-filter',
    '/*/*/(JobCheckpointIntegrationTests)|(JobSchedulingIntegrationTests)|(JobQueueIntegrationTests)|(JobGroupControlIntegrationTests)|(StreamWorkerTests)|(StreamWorkerIntegrationTests)|(JobTransactionIntegrationTests)/*')
```

`JobQueueIntegrationTests` includes the partial classes in
`JobMetricsIntegrationTests.cs` and `JobQueueEventIntegrationTests.cs`.
`StreamWorkerTests` likewise includes `StreamWorkerDeadLetterTests.cs`.
Remove `--treenode-filter` and its value to run the full executable. Substitute
`net10.0` in both commands for the other supported framework.
For parity with CI's component jobs, set
`$env:TUNIT_DISABLE_HTML_REPORTER = 'true'` before running the tests.

For a sequential diagnostic run, append `--maximum-parallel-tests 1`.

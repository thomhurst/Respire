#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'

$guardScript = Join-Path $PSScriptRoot 'Invoke-AgentDotNet.ps1'
$testRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("agent-dotnet-guard-{0}" -f [guid]::NewGuid())
$captureScript = Join-Path $testRoot 'Capture-Invocation.ps1'
$timeoutScript = Join-Path $testRoot 'Spawn-Child.ps1'
$boundedTimeoutScript = Join-Path $testRoot 'Bounded-Timeout.ps1'
$boundedCompletionPath = Join-Path $testRoot 'bounded-completed'
$boundedErrorPath = Join-Path $testRoot 'bounded-stderr'
$orphanParentScript = Join-Path $testRoot 'Spawn-OrphanParent.ps1'
$orphanIntermediateScript = Join-Path $testRoot 'Spawn-OrphanIntermediate.ps1'
$capturePath = Join-Path $testRoot 'capture.json'
$childPidPath = Join-Path $testRoot 'child.pid'
$normalExitChildPidPath = Join-Path $testRoot 'normal-exit-child.pid'
$orphanPidPath = Join-Path $testRoot 'orphan.pid'
$pwshPath = (Get-Process -Id $PID).Path

$resolvedTempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath())
$resolvedTestRoot = [System.IO.Path]::GetFullPath($testRoot)
if (-not $resolvedTestRoot.StartsWith($resolvedTempRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to use test directory outside temp root: $resolvedTestRoot"
}

function ConvertTo-PowerShellLiteral([string]$Value) {
    return "'" + $Value.Replace("'", "''") + "'"
}

function Get-SavedProcessIdentity([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) {
        throw "Fixture did not record its descendant process in $Path."
    }

    return Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
}

function Test-SavedProcessIsRunning($Identity) {
    try {
        $candidate = [System.Diagnostics.Process]::GetProcessById($Identity.ProcessId)
        try {
            return (-not $candidate.HasExited) -and
                $candidate.StartTime.ToUniversalTime().Ticks -eq $Identity.StartTimeUtcTicks
        }
        finally {
            $candidate.Dispose()
        }
    }
    catch [System.ArgumentException] {
        return $false
    }
}

function Stop-SavedProcess($Identity) {
    try {
        $candidate = [System.Diagnostics.Process]::GetProcessById($Identity.ProcessId)
        try {
            if ($candidate.StartTime.ToUniversalTime().Ticks -eq $Identity.StartTimeUtcTicks) {
                $candidate.Kill($true)
            }
        }
        finally {
            $candidate.Dispose()
        }
    }
    catch [System.ArgumentException] {
        Write-Verbose "Saved process $($Identity.ProcessId) already exited."
    }
}

function Invoke-Guard(
    [int]$TimeoutSeconds,
    [int]$MemoryLimitMb,
    [int]$PollIntervalMilliseconds,
    [string[]]$Arguments) {
    $argumentLiterals = ($Arguments | ForEach-Object { ConvertTo-PowerShellLiteral $_ }) -join ', '
    $command = "& $(ConvertTo-PowerShellLiteral $guardScript) " +
        "-DotNetPath $(ConvertTo-PowerShellLiteral $pwshPath) " +
        "-TimeoutSeconds $TimeoutSeconds " +
        "-MemoryLimitMb $MemoryLimitMb " +
        "-PollIntervalMilliseconds $PollIntervalMilliseconds " +
        "-DotNetArguments @($argumentLiterals)"
    $command += '; exit $LASTEXITCODE'
    $encodedCommand = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))

    & $pwshPath -NoProfile -OutputFormat Text -EncodedCommand $encodedCommand
    return $LASTEXITCODE
}

# Each timeout scenario needs its fixture to start a descendant and record it
# before the guard's deadline. Fresh PowerShell startup on a busy hosted runner
# can take longer than a short deadline, so a timeout that kills the fixture
# before it records the descendant retries with a longer deadline instead of
# failing. Every attempt still proves the timeout exit code, and the caller
# checks cleanup of the recorded descendant.
function Invoke-GuardUntilFixtureRecordsDescendant(
    [string]$Scenario,
    [int[]]$TimeoutSeconds,
    [int]$PollIntervalMilliseconds,
    [string]$PidPath,
    [string[]]$Arguments) {
    foreach ($timeout in $TimeoutSeconds) {
        $guardExitCode = Invoke-Guard `
            -TimeoutSeconds $timeout `
            -MemoryLimitMb 512 `
            -PollIntervalMilliseconds $PollIntervalMilliseconds `
            -Arguments $Arguments

        if ($guardExitCode -ne 124) {
            throw "$Scenario returned $guardExitCode instead of 124."
        }

        if (Test-Path -LiteralPath $PidPath) {
            return
        }

        Write-Warning "$Scenario fixture did not record its descendant before the ${timeout}s deadline; retrying with a longer deadline."
    }

    throw "$Scenario fixture did not start before any deadline ($($TimeoutSeconds -join 's, ')s)."
}

New-Item -ItemType Directory -Path $testRoot | Out-Null

try {
    @'
param(
    [string]$OutputPath,
    [Parameter(ValueFromRemainingArguments)]
    [string[]]$ForwardedArguments
)

[pscustomobject]@{
    Arguments = $ForwardedArguments
    BuildInParallel = $env:BuildInParallel
    MsBuildDisableNodeReuse = $env:MSBUILDDISABLENODEREUSE
    UseSharedCompilation = $env:UseSharedCompilation
    Priority = if ($IsWindows) {
        (Get-Process -Id $PID).PriorityClass.ToString()
    }
    else {
        (& ps -o ni= -p $PID).Trim()
    }
} | ConvertTo-Json | Set-Content -LiteralPath $OutputPath
'@ | Set-Content -LiteralPath $captureScript

    $guardExitCode = Invoke-Guard `
        -TimeoutSeconds 30 `
        -MemoryLimitMb 512 `
        -PollIntervalMilliseconds 100 `
        -Arguments @('-NoProfile', '-File', $captureScript, $capturePath, 'alpha', 'two words')

    if ($guardExitCode -ne 0) {
        throw "Guarded argument-forwarding command failed with exit code $guardExitCode."
    }

    $capture = Get-Content -LiteralPath $capturePath -Raw | ConvertFrom-Json
    if (($capture.Arguments -join '|') -ne 'alpha|two words') {
        throw "Arguments were not forwarded exactly: $($capture.Arguments -join '|')"
    }

    if (($capture.BuildInParallel -ne 'false') -or
        ($capture.MsBuildDisableNodeReuse -ne '1') -or
        ($capture.UseSharedCompilation -ne 'false')) {
        throw 'Guarded build environment was not applied to the child process.'
    }

    if (($IsWindows -and $capture.Priority -ne 'BelowNormal') -or
        ((-not $IsWindows) -and [int]$capture.Priority -le 0)) {
        throw "Guarded child priority was not lowered: $($capture.Priority)"
    }

    @'
param(
    [string]$ChildPidPath,
    [int]$ParentDelayMilliseconds = 60000
)

$startProcessParameters = @{
    FilePath = (Get-Process -Id $PID).Path
    ArgumentList = @('-NoProfile', '-Command', 'Start-Sleep -Seconds 60')
    PassThru = $true
}
if ($IsWindows) {
    $startProcessParameters.WindowStyle = 'Hidden'
}
else {
    # The fixture needs a sleeping descendant, not another PowerShell runtime.
    # Keep the macOS process tree within the existing 512 MB test budget.
    $startProcessParameters.FilePath = '/bin/sleep'
    $startProcessParameters.ArgumentList = @('60')
}

$child = Start-Process @startProcessParameters
# Publish the record with a rename so a deadline cannot expose a partial file.
$pendingPidPath = "$ChildPidPath.pending"
[pscustomobject]@{
    ProcessId = $child.Id
    StartTimeUtcTicks = $child.StartTime.ToUniversalTime().Ticks
} | ConvertTo-Json | Set-Content -LiteralPath $pendingPidPath
Move-Item -LiteralPath $pendingPidPath -Destination $ChildPidPath -Force
Start-Sleep -Milliseconds $ParentDelayMilliseconds
'@ | Set-Content -LiteralPath $timeoutScript

    $guardExitCode = Invoke-Guard `
        -TimeoutSeconds 30 `
        -MemoryLimitMb 512 `
        -PollIntervalMilliseconds 100 `
        -Arguments @('-NoProfile', '-File', $timeoutScript, $normalExitChildPidPath, '0')

    if ($guardExitCode -ne 0) {
        throw "Normal-exit cleanup command failed with exit code $guardExitCode."
    }

    $normalExitChild = Get-SavedProcessIdentity $normalExitChildPidPath
    if (Test-SavedProcessIsRunning $normalExitChild) {
        throw "Normal-exit descendant process $($normalExitChild.ProcessId) is still running."
    }

    # The fixture's descendant sleeps 60 seconds, longer than the last deadline,
    # so every attempt still needs the timeout to stop it.
    Invoke-GuardUntilFixtureRecordsDescendant `
        -Scenario 'Timeout' `
        -TimeoutSeconds @(2, 10, 30) `
        -PollIntervalMilliseconds 100 `
        -PidPath $childPidPath `
        -Arguments @('-NoProfile', '-File', $timeoutScript, $childPidPath)

    $timedOutChild = Get-SavedProcessIdentity $childPidPath
    if (Test-SavedProcessIsRunning $timedOutChild) {
        throw "Timed-out descendant process $($timedOutChild.ProcessId) is still running."
    }

    if (-not $IsWindows) {
        @'
param([string]$PidPath)

$child = Start-Process -FilePath '/bin/sleep' -ArgumentList @('60') -PassThru
$pendingPidPath = "$PidPath.pending"
[pscustomobject]@{
    ProcessId = $child.Id
    StartTimeUtcTicks = $child.StartTime.ToUniversalTime().Ticks
} | ConvertTo-Json | Set-Content -LiteralPath $pendingPidPath
Move-Item -LiteralPath $pendingPidPath -Destination $PidPath -Force
'@ | Set-Content -LiteralPath $orphanIntermediateScript

        @'
param(
    [string]$IntermediateScript,
    [string]$PidPath
)

$intermediate = Start-Process `
    -FilePath (Get-Process -Id $PID).Path `
    -ArgumentList @(
        '-NoProfile',
        '-File',
        $IntermediateScript,
        $PidPath) `
    -PassThru
$intermediate.WaitForExit()
Start-Sleep -Seconds 60
'@ | Set-Content -LiteralPath $orphanParentScript

        # This fixture starts two PowerShell hosts before it records the orphan.
        Invoke-GuardUntilFixtureRecordsDescendant `
            -Scenario 'Unix orphan timeout' `
            -TimeoutSeconds @(4, 12, 30) `
            -PollIntervalMilliseconds 10000 `
            -PidPath $orphanPidPath `
            -Arguments @(
                '-NoProfile',
                '-File',
                $orphanParentScript,
                $orphanIntermediateScript,
                $orphanPidPath)

        $orphan = Get-SavedProcessIdentity $orphanPidPath
        if (Test-SavedProcessIsRunning $orphan) {
            throw "Reparented Unix descendant process $($orphan.ProcessId) is still running."
        }
    }

    @'
param([string]$CompletionPath)

# Leave headroom for the runner to schedule timeout cleanup after one second.
# The fixture still completes well before the full ten-second poll.
Start-Sleep -Seconds 5
[IO.File]::WriteAllText($CompletionPath, [DateTimeOffset]::UtcNow.ToString('o'))
'@ | Set-Content -LiteralPath $boundedTimeoutScript

    # Prove the fixture reaches its completion marker with an ample deadline.
    # The short-deadline case must interrupt it, even with a longer poll interval.
    $guardExitCode = Invoke-Guard `
        -TimeoutSeconds 30 `
        -MemoryLimitMb 512 `
        -PollIntervalMilliseconds 10000 `
        -Arguments @('-NoProfile', '-File', $boundedTimeoutScript, $boundedCompletionPath)

    if ($guardExitCode -ne 0 -or
        -not (Test-Path -LiteralPath $boundedCompletionPath)) {
        throw "Bounded-timeout positive control did not complete (exit $guardExitCode)."
    }
    Remove-Item -LiteralPath $boundedCompletionPath

    # An outer stopwatch also measures fresh host startup, Add-Type compilation,
    # and cleanup. Observe interruption instead: without the remaining-deadline
    # wait clamp, the child exits naturally and writes the marker before the
    # guard reports 124 for noticing an expired deadline after WaitForExit.
    $savedCleanupDiagnostics = $env:RESPIRE_AGENT_CLEANUP_DIAGNOSTICS
    try {
        $env:RESPIRE_AGENT_CLEANUP_DIAGNOSTICS = '1'
        $guardExitCode = Invoke-Guard `
            -TimeoutSeconds 1 `
            -MemoryLimitMb 512 `
            -PollIntervalMilliseconds 10000 `
            -Arguments @('-NoProfile', '-File', $boundedTimeoutScript, $boundedCompletionPath) 2> $boundedErrorPath
    }
    finally {
        $env:RESPIRE_AGENT_CLEANUP_DIAGNOSTICS = $savedCleanupDiagnostics
    }

    $boundedError = Get-Content -LiteralPath $boundedErrorPath -Raw
    if ($boundedError) {
        [Console]::Error.WriteLine($boundedError.TrimEnd())
    }
    if ($guardExitCode -ne 124) {
        throw "Bounded timeout returned $guardExitCode instead of 124."
    }

    # Stop-ProcessTree flushes these records after attempting containment and
    # fallback cleanup. The first timeout warning must follow that flush even
    # when the stderr writer returns immediately.
    $cleanupRecord = ([string]$boundedError).IndexOf('guard-cleanup ', [StringComparison]::Ordinal)
    $warning = ([string]$boundedError).IndexOf('Agent dotnet command exceeded 1s timeout.', [StringComparison]::Ordinal)
    if ($cleanupRecord -lt 0 -or $warning -le $cleanupRecord) {
        throw 'Bounded timeout warning did not follow process-tree cleanup evidence.'
    }

    if (Test-Path -LiteralPath $boundedCompletionPath) {
        $completionTime = Get-Content -LiteralPath $boundedCompletionPath -Raw
        throw "Bounded timeout allowed the child to complete at $completionTime before interruption."
    }

    $guardExitCode = Invoke-Guard `
        -TimeoutSeconds 30 `
        -MemoryLimitMb 64 `
        -PollIntervalMilliseconds 100 `
        -Arguments @('-NoProfile', '-Command', 'Start-Sleep -Seconds 60')

    if ($guardExitCode -ne 137) {
        throw "Memory limit returned $guardExitCode instead of 137."
    }

    Write-Output 'OK forwarding, normal-exit cleanup, bounded timeout, timeout cleanup, and memory limit passed.'
}
finally {
    foreach ($pidPath in @($childPidPath, $normalExitChildPidPath, $orphanPidPath)) {
        if (Test-Path -LiteralPath $pidPath) {
            Stop-SavedProcess (Get-SavedProcessIdentity $pidPath)
        }
    }

    if (Test-Path -LiteralPath $testRoot) {
        Remove-Item -LiteralPath $testRoot -Recurse -Force
    }
}

# Every failed assertion throws before reaching this line. Only expected child
# timeout/memory exit codes must not leak into the Actions pwsh exit check.
exit 0

#!/usr/bin/env pwsh
# Exercise Enable-AutoMerge.ps1 and Assert-PrGreen.ps1 -ForAutoMerge against isolated
# GitHub responses: arming must wait for nothing but the review, and must refuse drafts,
# failures, a missing or running review, a blocking review, and conflicts. A failed
# Performance gate verdict passes only when a writer applied the acceptance label after it.
# A CodeRabbit review with a finding heading passes only once a writer's marked comment links it.
$ErrorActionPreference = 'Stop'
$testRoot = Join-Path ([IO.Path]::GetTempPath()) "enable-auto-merge-$([guid]::NewGuid().ToString('N'))"
$pwshPath = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
try {
    New-Item -ItemType Directory -Path $testRoot | Out-Null
    $runner = Join-Path $testRoot 'runner.ps1'
    @'
param($Scripts, $DataPath, $PwshPath, [switch]$Gate, [string]$Mode = 'merge', $ExpectedHead)
$ErrorActionPreference = 'Stop'
$data = Get-Content -LiteralPath $DataPath -Raw | ConvertFrom-Json
function global:gh {
    $global:LASTEXITCODE = 0
    if ($args[0] -eq 'pr' -and $args[1] -eq 'view') {
        if ($args -contains 'headRefOid' -and $args -contains '--jq') { return $data.Head }
        return @{
            headRefOid = $data.Head; state = 'OPEN'; isDraft = $data.IsDraft
            mergeable = $data.Mergeable; mergeStateStatus = $data.MergeState
            statusCheckRollup = $data.Checks; latestReviews = @($data.LatestReviews | Where-Object { $_ }); commits = @()
            author = @{ login = 'maintainer' }
            labels = @($data.Labels | ForEach-Object { @{ name = $_ } }); body = $data.Body
        } | ConvertTo-Json -Depth 6 -Compress
    }
    if ($args[0] -eq 'api' -and $args[1] -like 'repos/*/issues/*/events') {
        return @($data.LabelEvents | ForEach-Object { $_ | ConvertTo-Json -Compress })
    }
    if ($args[0] -eq 'api' -and $args[1] -match '^repos/[^/]+/[^/]+/collaborators/([^/]+)/permission$') {
        return $(if (@($data.Writers) -contains $Matches[1]) { 'write' } else { 'read' })
    }
    if ($args[0] -eq 'api' -and $args[1] -like 'repos/*/actions/runs?head_sha=*') {
        # Every fixture run is a pull request event unless listed in ManualRuns.
        $ids = @($data.Checks | Where-Object { "$($_.detailsUrl)" -match '/actions/runs/(\d+)' } | ForEach-Object { [long]($_.detailsUrl -replace '^.*/actions/runs/(\d+).*$', '$1') })
        return @($ids | Sort-Object -Unique | Where-Object { @($data.ManualRuns) -notcontains $_ })
    }
    if ($args[0] -eq 'api' -and $args[1] -eq 'graphql') {
        return '{"data":{"repository":{"pullRequest":{"reviewThreads":{"nodes":[],"pageInfo":{"hasNextPage":false}}}}}}'
    }
    if ($args[0] -eq 'api' -and $args[1] -like 'repos/*/pulls/*/reviews*') {
        return @($data.RestReviews | Where-Object { $_ } | ForEach-Object { $_ | ConvertTo-Json -Compress })
    }
    if ($args[0] -eq 'api' -and $args[1] -like 'repos/*/issues/*/comments*') {
        $comments = @($data.Comments | Where-Object { $_ })
        if ($data.ReviewBody) { $comments = @(@{ login = 'github-actions[bot]'; createdAt = '2026-01-01T00:00:00Z'; body = $data.ReviewBody }) + $comments }
        return @($comments | ForEach-Object { $_ | ConvertTo-Json -Compress })
    }
    if ($args[0] -eq 'pr' -and $args[1] -eq 'merge') {
        Set-Content -LiteralPath $data.Armed -Value ($args -join ' ')
        return
    }
    throw "Unexpected GitHub command: $args"
}
function global:pwsh {
    $index = [Array]::IndexOf($args, '-ExpectedHead')
    $expected = if ($index -ge 0) { $args[$index + 1] } else { '' }
    $mode = if ($args -contains '-ForAutoMerge') { 'auto' } else { 'merge' }
    & $PwshPath -NoProfile -File $PSCommandPath -Scripts $Scripts -DataPath $DataPath -PwshPath $PwshPath -Gate -ExpectedHead $expected -Mode $mode
    $global:LASTEXITCODE = $LASTEXITCODE
}
if ($Gate) {
    $parameters = @{ Pr = 1; Repo = 'fixture/repo'; ForAutoMerge = ($Mode -eq 'auto') }
    if ($ExpectedHead) { $parameters.ExpectedHead = $ExpectedHead }
    & (Join-Path $Scripts 'Assert-PrGreen.ps1') @parameters
} else {
    & (Join-Path $Scripts 'Enable-AutoMerge.ps1') -Pr 1 -Repo 'fixture/repo'
}
exit $LASTEXITCODE
'@ | Set-Content -LiteralPath $runner

    $head = 'c' * 40
    function New-Review([string]$Verdict) {
        "<!-- claude-code-review -->`n## Review`n`nLooks good.`n<!-- REVIEW_HEAD_SHA: $head -->`n<!-- REVIEW_VERDICT: $Verdict -->"
    }
    function New-Check([string]$Name, [string]$Status, [string]$Conclusion) {
        @{ name = $Name; status = $Status; conclusion = $Conclusion }
    }
    function New-RunCheck([string]$Workflow, [long]$RunId, [string]$Name, [string]$Status, [string]$Conclusion) {
        @{
            name = $Name; status = $Status; conclusion = $Conclusion; workflowName = $Workflow
            detailsUrl = "https://github.com/fixture/repo/actions/runs/$RunId/job/1"
        }
    }
    $reviewDone = New-Check 'claude-review' 'COMPLETED' 'SUCCESS'
    $ciPending = New-Check 'CI Passed' 'IN_PROGRESS' $null
    # A ready PR sent back to draft and promoted again: the first CI run was cancelled,
    # the draft run skipped, and the newest run is in progress on the same head.
    $cancelledRun = @(
        (New-RunCheck 'CI' 10 'build' 'COMPLETED' 'CANCELLED'),
        (New-RunCheck 'CI' 10 'CI Passed' 'COMPLETED' 'FAILURE'),
        (New-RunCheck 'CI' 11 'build' 'COMPLETED' 'SKIPPED')
    )
    function New-GateVerdict([string]$Name = 'Performance gate') {
        $check = New-RunCheck 'Performance gate' 40 $Name 'COMPLETED' 'FAILURE'
        $check.completedAt = '2026-01-01T10:00:00Z'
        $check
    }
    $accepted = @{
        Checks = @($reviewDone, $ciPending, (New-GateVerdict)); Labels = @('accept-performance-regression')
        Body = "Pads hot fields.`n`n## Accepted performance regression`n`nConnectAndDispose allocates 240 B more per connection."
        LabelEvents = @(@{ login = 'maintainer'; createdAt = '2026-01-01T11:00:00Z' }); Writers = @('maintainer')
    }
    function New-Accepted([hashtable]$Overrides = @{}) {
        $scenario = $accepted.Clone()
        foreach ($key in $Overrides.Keys) { $scenario[$key] = $Overrides[$key] }
        $scenario
    }
    # CodeRabbit is not a required reviewer. Its top-level review with a finding heading
    # blocks until a writer's REVIEW_DISPOSITION comment, posted after it, links the review.
    $rabbitBody = "**Actionable comments posted: 0**`n`n#### Architecture Findings`n`n- Repeat layout split (trivial)."
    $rabbitLatest = @(@{ author = @{ login = 'coderabbitai' }; state = 'COMMENTED'; submittedAt = '2026-01-01T10:00:00Z'; body = $rabbitBody })
    $rabbitRest = @(@{ id = 6432629231; login = 'coderabbitai[bot]'; type = 'Bot'; state = 'COMMENTED'; submittedAt = '2026-01-01T10:00:00Z' })
    $rabbitLink = 'https://github.com/fixture/repo/pull/1#pullrequestreview-6432629231'
    function New-Disposition([string]$Login = 'maintainer', [string]$CreatedAt = '2026-01-01T11:00:00Z', [string]$Link = $rabbitLink, [string]$Marker = '<!-- REVIEW_DISPOSITION -->') {
        @{ login = $Login; createdAt = $CreatedAt; body = "<!-- issue-pr-loop -->`n$Marker`nDisposition of the [CodeRabbit review]($Link): declined, non-blocking." }
    }
    function New-Rabbit([hashtable]$Overrides = @{}) {
        $scenario = @{ LatestReviews = $rabbitLatest; RestReviews = $rabbitRest; Writers = @('maintainer'); Comments = @(New-Disposition) }
        foreach ($key in $Overrides.Keys) { $scenario[$key] = $Overrides[$key] }
        $scenario
    }
    $base = @{ IsDraft = $false; Mergeable = 'MERGEABLE'; MergeState = 'BLOCKED'; Checks = @($reviewDone, $ciPending); Verdict = 'CLEAR' }

    $scenarios = [ordered]@{
        'pending CI arms'       = @{ Arms = $true }
        'draft'                 = @{ IsDraft = $true; MergeState = 'DRAFT' }
        'failed check'          = @{ Checks = @($reviewDone, $ciPending, (New-Check 'Writer invariants (net10.0)' 'COMPLETED' 'FAILURE')) }
        'review still running'  = @{ Checks = @((New-Check 'claude-review' 'IN_PROGRESS' $null), $ciPending) }
        'manual review only'    = @{ Checks = @($ciPending); Arms = $true }
        'review missing'        = @{ Checks = @($ciPending); Verdict = $null }
        'blocking review'       = @{ Verdict = 'BLOCKING' }
        'superseded cancelled run arms' = @{ Checks = @($reviewDone) + $cancelledRun + @(New-RunCheck 'CI' 12 'build' 'IN_PROGRESS' $null); Arms = $true }
        'newest run failed'     = @{ Checks = @($reviewDone) + $cancelledRun + @(New-RunCheck 'CI' 12 'build' 'COMPLETED' 'FAILURE') }
        'skipped run keeps failure' = @{ Checks = @($reviewDone) + $cancelledRun }
        'benchmark run kept'    = @{ Checks = @($reviewDone, $ciPending, (New-RunCheck 'Performance gate' 20 'compare' 'COMPLETED' 'FAILURE'), (New-RunCheck 'Performance gate' 21 'compare' 'COMPLETED' 'SUCCESS')) }
        'manual run kept'       = @{ Checks = @($reviewDone, $ciPending, (New-RunCheck 'Stress Tests' 30 'stress' 'COMPLETED' 'FAILURE'), (New-RunCheck 'Stress Tests' 31 'stress' 'COMPLETED' 'SUCCESS')); ManualRuns = @(30, 31) }
        'other workflow failed' =@{ Checks = @($reviewDone) + $cancelledRun + @((New-RunCheck 'CI' 12 'build' 'IN_PROGRESS' $null), (New-RunCheck 'Docs' 9 'build' 'COMPLETED' 'FAILURE')) }
        'conflicts'             = @{ Mergeable = 'CONFLICTING'; MergeState = 'DIRTY' }
        'performance gate failed' = @{ Checks = $accepted.Checks }
        'accepted regression arms' = New-Accepted @{ Arms = $true }
        'acceptance before verdict' = New-Accepted @{ LabelEvents = @(@{ login = 'maintainer'; createdAt = '2026-01-01T09:00:00Z' }) }
        'acceptance by reader'  = New-Accepted @{ LabelEvents = @(@{ login = 'contributor'; createdAt = '2026-01-01T11:00:00Z' }) }
        'reader relabelled last' = New-Accepted @{ LabelEvents = @(@{ login = 'maintainer'; createdAt = '2026-01-01T11:00:00Z' }, @{ login = 'contributor'; createdAt = '2026-01-01T12:00:00Z' }) }
        'acceptance label removed' = New-Accepted @{ Labels = @() }
        'acceptance without reason' = New-Accepted @{ Body = 'Pads hot fields.' }
        'acceptance covers verdict only' = New-Accepted @{ Checks = @($reviewDone, $ciPending, (New-GateVerdict 'Repeat connection-establishment / Compare (net11.0)')) }
        'undispositioned CodeRabbit review' = New-Rabbit @{ Comments = @() }
        'linked CodeRabbit disposition arms' = New-Rabbit @{ Arms = $true }
        'disposition without review link' = New-Rabbit @{ Comments = @(New-Disposition -Link 'https://github.com/fixture/repo/pull/1#pullrequestreview-64326292310') }
        'unmarked disposition' = New-Rabbit @{ Comments = @(New-Disposition -Marker '') }
        'disposition by reader' = New-Rabbit @{ Comments = @(New-Disposition -Login 'contributor') }
        'disposition before review' = New-Rabbit @{ Comments = @(New-Disposition -CreatedAt '2026-01-01T09:00:00Z') }
        'review by human named like the bot' = New-Rabbit @{ RestReviews = @(@{ id = 6432629231; login = 'coderabbitai'; type = 'User'; state = 'COMMENTED'; submittedAt = '2026-01-01T10:00:00Z' }) }
        'Codex review is not optional' = New-Rabbit @{ LatestReviews = @(@{ author = @{ login = 'chatgpt-codex-connector' }; state = 'COMMENTED'; submittedAt = '2026-01-01T10:00:00Z'; body = $rabbitBody }); RestReviews = @(@{ id = 6432629231; login = 'chatgpt-codex-connector[bot]'; type = 'Bot'; state = 'COMMENTED'; submittedAt = '2026-01-01T10:00:00Z' }) }
    }
    foreach ($name in $scenarios.Keys) {
        $scenario = $base.Clone()
        foreach ($key in $scenarios[$name].Keys) { $scenario[$key] = $scenarios[$name][$key] }
        $slug = $name -replace '\W', '-'
        $armed = Join-Path $testRoot "$slug.armed"
        $dataPath = Join-Path $testRoot "$slug.json"
        @{
            Head = $head; IsDraft = $scenario.IsDraft; Mergeable = $scenario.Mergeable; MergeState = $scenario.MergeState
            Checks = $scenario.Checks; Armed = $armed; ManualRuns = @($scenario.ManualRuns)
            Labels = @($scenario.Labels); Body = $scenario.Body; LabelEvents = @($scenario.LabelEvents); Writers = @($scenario.Writers)
            LatestReviews = @($scenario.LatestReviews); RestReviews = @($scenario.RestReviews); Comments = @($scenario.Comments)
            ReviewBody = if ($scenario.Verdict) { New-Review $scenario.Verdict }
        } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $dataPath

        & $pwshPath -NoProfile -File $runner -Scripts $PSScriptRoot -DataPath $dataPath -PwshPath $pwshPath
        if ($scenario.Arms) {
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $armed)) { throw "$name must arm auto-merge." }
            $call = (Get-Content -LiteralPath $armed -Raw).Trim()
            foreach ($required in @('--auto', '--squash', "--match-head-commit $head")) {
                if (-not $call.Contains($required)) { throw "$name armed without '$required': $call" }
            }
        }
        elseif ($LASTEXITCODE -eq 0 -or (Test-Path -LiteralPath $armed)) {
            throw "$name must not arm auto-merge."
        }
    }

    # The plain merge gate still needs every check terminal: pending CI must not merge now.
    $plainData = Join-Path $testRoot 'plain.json'
    @{
        Head = $head; IsDraft = $false; Mergeable = 'MERGEABLE'; MergeState = 'CLEAN'
        Checks = @($reviewDone, $ciPending); ReviewBody = (New-Review 'CLEAR'); Armed = (Join-Path $testRoot 'plain.armed')
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $plainData
    & $pwshPath -NoProfile -File $runner -Scripts $PSScriptRoot -DataPath $plainData -PwshPath $pwshPath -Gate -ExpectedHead $head 2>$null | Out-Null
    if ($LASTEXITCODE -eq 0) { throw 'The merge-now gate must deny pending checks.' }

    # A failed optional check makes GitHub report UNSTABLE. The merge-now gate allows it
    # only when that failure is the accepted Performance gate verdict.
    $ciPassed = New-Check 'CI Passed' 'COMPLETED' 'SUCCESS'
    $plainScenarios = [ordered]@{
        'accepted regression merges now' = @{ Merges = $true }
        'unaccepted regression stays UNSTABLE' = @{ Labels = @() }
        'other failure stays UNSTABLE' = @{ Checks = @($reviewDone, $ciPassed, (New-RunCheck 'Docs' 9 'build' 'COMPLETED' 'FAILURE')) }
    }
    foreach ($name in $plainScenarios.Keys) {
        $scenario = New-Accepted @{ Checks = @($reviewDone, $ciPassed, (New-GateVerdict)) }
        foreach ($key in $plainScenarios[$name].Keys) { $scenario[$key] = $plainScenarios[$name][$key] }
        $slug = $name -replace '\W', '-'
        $dataPath = Join-Path $testRoot "plain-$slug.json"
        @{
            Head = $head; IsDraft = $false; Mergeable = 'MERGEABLE'; MergeState = 'UNSTABLE'
            Checks = $scenario.Checks; ReviewBody = (New-Review 'CLEAR'); Armed = (Join-Path $testRoot "plain-$slug.armed")
            Labels = @($scenario.Labels); Body = $scenario.Body; LabelEvents = @($scenario.LabelEvents); Writers = @($scenario.Writers)
        } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $dataPath
        & $pwshPath -NoProfile -File $runner -Scripts $PSScriptRoot -DataPath $dataPath -PwshPath $pwshPath -Gate -ExpectedHead $head 2>$null | Out-Null
        if ($scenario.Merges -and $LASTEXITCODE -ne 0) { throw "$name must pass the merge-now gate." }
        if (-not $scenario.Merges -and $LASTEXITCODE -eq 0) { throw "$name must not pass the merge-now gate." }
    }

    Write-Host "OK all $($scenarios.Count) auto-merge scenarios and $($plainScenarios.Count) merge-now scenarios passed; merge-now gate denies pending CI."
} finally {
    $root = [IO.Path]::GetFullPath($testRoot)
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    if (-not $root.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe fixture cleanup path.' }
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

# The last fixture run exits non-zero by design. The Actions pwsh shell exits with
# $LASTEXITCODE after the script, so report success explicitly.
exit 0

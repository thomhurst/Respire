#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'Start-IssuePrLoop.ps1'), [ref]$null, [ref]$errors)
if ($errors.Count) { throw ($errors -join [Environment]::NewLine) }

# Exercise a PR that changes between the list query and the Redis claim.
$loopMarker = '<!-- issue-pr-loop -->'
foreach ($definition in $ast.EndBlock.Statements) {
    if ($definition -is [Management.Automation.Language.FunctionDefinitionAst]) {
        . ([scriptblock]::Create($definition.Extent.Text))
    }
}
$surveyStats = @{}
$runCompleted = @{}
$script:promoted = [Collections.Generic.HashSet[int]]::new()
$script:lockCalls = @()
$script:item = New-Candidate 'pr' 7 2 'open' $false ''
function Get-Candidates { $script:item }
function Get-Deferrals { @{} }
function Get-ReferenceStates { @{} }
function Get-CurrentFingerprint { $script:fresh }
function Get-DeferralNote {}
function Invoke-Locks($Arguments) {
    $script:lockCalls += $Arguments[0]
    @{ ExitCode = 0; Output = '' }
}
$script:fresh = 'merged'
if ($null -ne (Select-Item) -or ($script:lockCalls -join ',') -ne 'acquire,release') {
    throw 'A PR changed under its claim. Release it before dispatch.'
}
$script:fresh = 'open'
if ((Select-Item).Number -ne 7) { throw 'An unchanged PR must still dispatch.' }

$pr = [pscustomobject]@{
    number = 7; state = 'OPEN'; headRefOid = 'head'; mergeable = 'MERGEABLE'
    mergeStateStatus = 'CLEAN'; autoMergeRequest = $null; isDraft = $false
    author = @{ login = 'author' }; statusCheckRollup = @(); labels = @(); comments = @(); reviews = @()
}
$open = Get-PrFingerprint $pr
$pr.state = 'MERGED'
if ($open -eq (Get-PrFingerprint $pr)) { throw 'Closing the PR must invalidate its assignment.' }
$pr.state = 'OPEN'
$pr.autoMergeRequest = @{ enabledAt = '2026-10-01' }
if ($open -eq (Get-PrFingerprint $pr)) { throw 'Arming auto-merge must invalidate its assignment.' }

$pr.statusCheckRollup = @([pscustomobject]@{ name = 'ci'; status = 'IN_PROGRESS' })
$review = Get-PrFingerprint $pr -ReviewWait
$pr.statusCheckRollup = @([pscustomobject]@{ name = 'ci'; conclusion = 'SUCCESS' })
if ($review -ne (Get-PrFingerprint $pr -ReviewWait)) { throw 'Passing checks must not wake a review wait.' }
$pr.statusCheckRollup[0].conclusion = 'FAILURE'
if ($review -eq (Get-PrFingerprint $pr -ReviewWait)) { throw 'A failed check must wake a review wait.' }

$summary = [pscustomobject]@{ id = 'summary'; body = 'Review pending'; createdAt = '2026-12-01T00:00:00Z' }
$pr.comments = @($summary)
$script:item | Add-Member ReviewFingerprint (Get-PrFingerprint $pr -ReviewWait) -Force
$deferrals = @{ 'pr-7' = "$($script:item.ReviewFingerprint)|wait=review" }
if (-not (Test-Deferred $script:item $deferrals @{})) { throw 'The unchanged review wait must remain deferred.' }
$summary.body = 'Review complete'
$script:item.ReviewFingerprint = Get-PrFingerprint $pr -ReviewWait
if (Test-Deferred $script:item $deferrals @{}) { throw 'An edited reviewer verdict must wake the waiting PR.' }

# `gh pr list` truncates status checks at 100; the survey must read the full PR, or its
# fingerprint never matches the one read after the claim and the PR is never dispatched.
$repoSlug = 'owner/repo'
$prFields = 'number,statusCheckRollup,comments,reviews'
function New-TestPr([int]$Number, [int]$Checks) {
    [pscustomobject]@{
        number = $Number; state = 'OPEN'
        statusCheckRollup = @(1..$Checks | ForEach-Object { [pscustomobject]@{ name = "check-$_"; conclusion = 'SKIPPED' } })
        comments = @(); reviews = @()
    }
}
$script:viewed = @()
function gh {
    $global:LASTEXITCODE = 0
    if ($args[1] -eq 'list') { return ConvertTo-Json -Depth 5 -InputObject @((New-TestPr 1 100), (New-TestPr 2 3)) }
    $script:viewed += [int]$args[2]
    ConvertTo-Json -Depth 5 -InputObject (New-TestPr ([int]$args[2]) 150)
}
$surveyed = @(Get-OpenPrs)
if (($script:viewed -join ',') -ne '1') { throw 'Only a PR whose list result may be truncated must be re-read.' }
if (@($surveyed[0].statusCheckRollup).Count -ne 150) { throw 'A PR with 100 listed checks must be surveyed with all of its checks.' }
if (@($surveyed[1].statusCheckRollup).Count -ne 3) { throw 'A complete list result must be used as is.' }
Remove-Item Function:gh

$stopFile = New-TemporaryFile
try {
    $requestTime = $stopFile.LastWriteTimeUtc
    if (-not (Test-StopRequested $stopFile $requestTime.AddMinutes(-1))) { throw 'An active worker missed the stop request.' }
    if (Test-StopRequested $stopFile $requestTime.AddMinutes(1)) { throw 'A new worker consumed an old stop request.' }
}
finally { Remove-Item -LiteralPath $stopFile }

if (((Get-ReasonReferences 'blocked by #12; run #45983690868' 7) -join ',') -ne '12') {
    throw 'Workflow run IDs must not become issue references.'
}

Write-Host 'Issue/PR loop dispatch tests passed.'

function Assert-Equal($Actual, $Expected, [string]$Message) {
    if (($Actual | ConvertTo-Json -Compress -Depth 10) -ne ($Expected | ConvertTo-Json -Compress -Depth 10)) {
        throw "$Message. Expected '$Expected', got '$Actual'."
    }
}


function Invoke-Locks($Arguments) { @{ ExitCode = 0; Output = $script:busy } }
$TriageBatch = 1
$pool = @(@{Kind='pr'; Number=1}, @{Kind='issue'; Number=2})
$script:busy = "pr-1`nissue-2"
Assert-Equal @(Select-FreeAuditItems $pool).Count 0 'No worker for a busy batch'
$script:busy = 'pr-1'
Assert-Equal (Select-FreeAuditItems $pool).Number 2 'Replace busy items before limiting the batch'

$repoSlug = 'test/repo'
# A live driver owns the file only for the duration of its scan. Simulate
# interruption before the success marker and then a second driver's arrival.
$fixture = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N')))
try {
    $unitsFile = Join-Path $fixture 'units.jsonl'
    $reportSlug = $repoSlug
    $since = [datetime]::MinValue
    $run = @{ Usage = @{ input_tokens = 30 } }
    $script:lastPrs = @()
    $issue = New-Candidate 'issue' 123 6 'abc' $false
    Write-UnitRecord 'a' $issue 'opened #50 closing #45' '' 0 24
    Write-UnitRecord 'b' $issue 'waiting #123: run 12345678' '' 0 11
    $rows = @(Get-LoopRecords $unitsFile)
    Assert-Equal $rows[0].number 123 'Keep the assignment separate from delivery'
    Assert-Equal $rows[0].deliveryPr 50 'Identify the delivered PR'
    Assert-Equal $rows[0].closingIssue 45 'Identify the actual child'
    Assert-Equal $rows[0].usage.input_tokens 30 'Preserve provider usage'
    Assert-Equal $rows[1].deliveryPr $null 'An issue waiting on a workflow is not a PR'
    $scriptDir = New-Item -ItemType Directory -Path (Join-Path $fixture 'scripts')
    Copy-Item (Join-Path $PSScriptRoot 'Invoke-IsolatedPowerShell.ps1') $scriptDir
    $sweep = Join-Path $scriptDir 'sweep.ps1'
    $log = Join-Path $fixture 'sweep.log'
    $notice = 'Preserving worktree issue-1 : /fixture (new source or unknown output: test.txt)'
    Set-Content $sweep @("Write-Host '$notice'", 'Write-Host "sweep: removed 0 registered worktrees"')
    $failed = New-Item -ItemType Directory -Path (Join-Path $fixture 'failed')
    $broken = Join-Path $scriptDir 'broken.ps1'
    Set-Content $broken 'exit 1'
    Invoke-LoopMaintenance $failed $broken (Join-Path $failed 'first.log') 'test/repo' 3>$null
    Invoke-LoopMaintenance $failed $sweep (Join-Path $failed 'second.log') 'test/repo'
    Assert-Equal @(Get-Content (Join-Path $failed 'maintenance.jsonl')).Count 1 'A completed failure also consumes one maintenance interval'
    $active = [IO.File]::Open((Join-Path $fixture 'issue-pr-loop.maintenance'), 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        Invoke-LoopMaintenance $fixture $sweep $log 'test/repo'
        Assert-Equal (Test-Path $log) $false 'A concurrent driver must yield to ongoing maintenance'
    } finally { $active.Dispose() }
    $job = Start-ThreadJob -ScriptBlock ${function:Invoke-LoopMaintenance} -ArgumentList $fixture.FullName,$sweep,$log,'test/repo'
    Receive-Job $job -Wait -AutoRemoveJob
    Assert-Equal (Test-Path $log) $true 'A dropped handle permits immediate recovery'
    if (-not (Test-Path (Join-Path $fixture 'issue-pr-loop.recovery'))) { throw "Incomplete sweep: $(Get-Content $log)" }
    Assert-Equal (Get-Content (Join-Path $fixture 'issue-pr-loop.recovery')) $notice 'Publish preserved work for the next survey'
    Invoke-LoopMaintenance $fixture $sweep $log 'test/repo'
    Assert-Equal @(Get-Content (Join-Path $fixture 'maintenance.jsonl')).Count 1 'Share a completed scan across drivers'
} finally { Remove-Item -LiteralPath $fixture -Recurse -Force }

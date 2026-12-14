#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'WorktreeCleanup.ps1')
# Exercise the /var alias even when the macOS runner has a canonical TMPDIR.
$tempBase = if ($IsMacOS) { '/var/tmp/' } else { [IO.Path]::GetTempPath() }
$tempBase = [IO.Path]::GetFullPath($tempBase)
$testRoot = [IO.Path]::GetFullPath((Join-Path $tempBase "workflow-cleanup-$([Guid]::NewGuid().ToString('N'))"))
if (-not $testRoot.StartsWith($tempBase, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe fixture path.' }
$repo = Join-Path $testRoot 'repo'
$worktree = Join-Path $testRoot 'worktree'

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

try {
    New-Item -ItemType Directory -Path $repo | Out-Null
    git -C $repo init -b main --quiet
    git -C $repo config user.name 'Workflow Cleanup Test'
    git -C $repo config user.email 'workflow-cleanup@example.invalid'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../.gitignore') -Destination (Join-Path $repo '.gitignore')
    Add-Content -LiteralPath (Join-Path $repo '.gitignore') -Value "`n.env`nignored-source/"
    git -C $repo add .gitignore
    git -C $repo commit --quiet -m 'fixture'
    git -C $repo worktree add --quiet -b merged $worktree
    $head = git -C $repo rev-parse HEAD
    $removeArgs = @{ Repo = $repo; Worktree = $worktree }
    if ((Get-Command Clear-CompletedWorktreeArtifacts).Parameters.ContainsKey('ExpectedHead')) { $removeArgs.ExpectedHead = $head }

    foreach ($file in @('build.log', 'pressure.nettrace', 'pr-body.md', 'review-pr-body.md', 'sdk-review-disposition.md', 'rebase-validation.md', 'ci-fix-comment.md', 'throttle-issue.md', '.artifacts/run.txt')) {
        git -C $worktree check-ignore --quiet -- $file
        Assert-True ($LASTEXITCODE -eq 0) "Workflow output is not ignored: $file"
        Assert-True (Test-DisposableWorktreePath -Path $file) "Workflow output is not disposable: $file"
        $path = Join-Path $worktree $file
        New-Item -ItemType Directory -Path (Split-Path $path -Parent) -Force | Out-Null
        Set-Content -LiteralPath $path -Value 'temporary output'
    }

    foreach ($file in @('website/build/output.txt', 'website/.docusaurus/output.txt', 'benchmarks/Respire.ComparisonBenchmarks/.bdn/run/Generated.csproj')) {
        Assert-True (Test-DisposableWorktreePath -Path $file) "Repository build output is not disposable: $file"
        $path = Join-Path $worktree $file
        New-Item -ItemType Directory -Path (Split-Path $path -Parent) -Force | Out-Null
        Set-Content -LiteralPath $path -Value 'generated output'
    }

    $source = Join-Path $worktree 'NewFeature.cs'
    Set-Content -LiteralPath $source -Value 'untracked source'
    Clear-CompletedWorktreeArtifacts @removeArgs
    Assert-True (Test-Path -LiteralPath $source) 'Untracked source was removed.'
    Remove-Item -LiteralPath $source

    $settings = Join-Path $worktree '.env'
    Set-Content -LiteralPath $settings -Value 'local settings'
    if ($IsWindows) { (Get-Item -LiteralPath $settings -Force).Attributes = [IO.FileAttributes]::Hidden }
    Clear-CompletedWorktreeArtifacts @removeArgs
    Assert-True (Test-Path -LiteralPath $settings) 'Unknown ignored files were removed.'
    Remove-Item -LiteralPath $settings -Force

    $trackedLog = Join-Path $worktree 'tracked.log'
    Set-Content -LiteralPath $trackedLog -Value 'tracked fixture'
    git -C $worktree add --force tracked.log
    Clear-CompletedWorktreeArtifacts @removeArgs
    Assert-True (Test-Path -LiteralPath $trackedLog) 'Tracked log changes were discarded.'
    git -C $worktree reset --quiet HEAD -- tracked.log

    if ((Get-Command Clear-CompletedWorktreeArtifacts).Parameters.ContainsKey('WhatIf')) {
        Clear-CompletedWorktreeArtifacts @removeArgs -WhatIf
        Assert-True (Test-Path -LiteralPath $worktree) 'Dry run removed a worktree.'
    }
    Clear-CompletedWorktreeArtifacts @removeArgs
    Assert-True (Test-Path -LiteralPath (Join-Path $worktree '.gitignore')) 'Unattended cleanup removed checkout contents.'
    foreach ($file in @('build.log', 'pressure.nettrace', 'pr-body.md', 'review-pr-body.md', 'sdk-review-disposition.md', 'rebase-validation.md', 'ci-fix-comment.md', 'throttle-issue.md', '.artifacts/run.txt', 'website/build/output.txt', 'website/.docusaurus/output.txt', 'benchmarks/Respire.ComparisonBenchmarks/.bdn/run/Generated.csproj')) {
        Assert-True (-not (Test-Path -LiteralPath (Join-Path $worktree $file))) "Generated output survived cleanup: $file"
    }
    foreach ($path in @('src/source.log', 'src/pr-body.md', 'README.md', 'new-feature.md', '.env')) {
        Assert-True (-not (Test-DisposableWorktreePath -Path $path)) "Source or unknown file marked disposable: $path"
    }

    # Merged-worktree removal applies the same rules, then removes the whole checkout.
    foreach ($file in @('build.log', '.artifacts/run.txt', 'website/build/output.txt')) {
        $path = Join-Path $worktree $file
        New-Item -ItemType Directory -Path (Split-Path $path -Parent) -Force | Out-Null
        Set-Content -LiteralPath $path -Value 'generated output'
    }
    $removeMerged = @{ Repo = $repo; Worktree = $worktree; ExpectedHead = $head }
    if ($IsMacOS) {
        $harness = Join-Path $repo '.worktrees/harness'
        git -C $repo worktree add --quiet --detach $harness
        $physicalRepo = git -C $repo rev-parse --show-toplevel
        Assert-True ($physicalRepo -clike '/private/var/*') 'Git did not report the physical path for the /var fixture.'
        $output = Remove-MergedWorktree -Repo $physicalRepo -Worktree $harness -ExpectedHead $head 6>&1
        Assert-True (($output -join "`n") -match 'main checkout or harness-managed worktree') 'Cleanup did not recognize the harness path through /var.'
        Assert-True (Test-Path -LiteralPath (Join-Path $harness '.git')) 'Harness-managed worktree was removed.'
    }
    foreach ($case in @(
            @{ Name = 'untracked source'; Path = 'NewFeature.cs' },
            @{ Name = 'unknown ignored file'; Path = '.env' },
            @{ Name = 'ignored source directory'; Path = 'ignored-source/keep.cs' })) {
        $path = Join-Path $worktree $case.Path
        New-Item -ItemType Directory -Path (Split-Path $path -Parent) -Force | Out-Null
        Set-Content -LiteralPath $path -Value 'keep'
        $null = Remove-MergedWorktree @removeMerged
        Assert-True (Test-Path -LiteralPath $path) "Merged-worktree removal deleted $($case.Name)."
        Remove-Item -LiteralPath (Join-Path $worktree ($case.Path -split '/')[0]) -Recurse -Force
    }
    Set-Content -LiteralPath (Join-Path $worktree '.gitignore') -Value 'tracked edit'
    $null = Remove-MergedWorktree @removeMerged
    Assert-True ((Get-Content -LiteralPath (Join-Path $worktree '.gitignore')) -eq 'tracked edit') 'Merged-worktree removal discarded a tracked change.'
    git -C $worktree checkout --quiet -- .gitignore
    $null = Remove-MergedWorktree -Repo $repo -Worktree $worktree -ExpectedHead '0000000000000000000000000000000000000000'
    Assert-True (Test-Path -LiteralPath $worktree) 'Merged-worktree removal ignored a changed HEAD.'
    Assert-True ((Remove-MergedWorktree @removeMerged -WhatIf) -eq 'preview' -and (Test-Path -LiteralPath $worktree)) 'Dry run removed a merged worktree.'
    Assert-True ((Remove-MergedWorktree @removeMerged) -eq $true) 'Clean merged worktree with generated output was not removed.'
    Assert-True (-not (Test-Path -LiteralPath $worktree)) 'Merged worktree directory survived removal.'
    Assert-True (@(git -C $repo worktree list --porcelain) -notcontains 'branch refs/heads/merged') 'Merged worktree registration survived removal.'
    git -C $repo show-ref --verify --quiet refs/heads/merged
    Assert-True ($LASTEXITCODE -eq 0) 'Removal without -DeleteBranch deleted the local branch.'
    Write-Host 'OK workflow artifact cleanup tests passed.'
}
finally {
    if (Test-Path -LiteralPath $testRoot) { Remove-Item -LiteralPath $testRoot -Recurse -Force }
}

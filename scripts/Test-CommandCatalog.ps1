#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'

$fixtureRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('respire-catalog-' + [Guid]::NewGuid().ToString('N'))
$redisPath = Join-Path $fixtureRoot 'redis'
$valkeyPath = Join-Path $fixtureRoot 'valkey'
$outputPath = Join-Path $fixtureRoot 'RespireCommands.g.cs'
$versionOutputPath = Join-Path $fixtureRoot 'CommandIntroductions.g.cs'

function Write-CommandFixture([string] $Path, [string] $File, [string] $Name, [object] $Flags,
    [string] $Container = '', [string] $Group = 'string', [string] $Since = '') {
    $definition = @{ group = $Group; command_flags = $Flags }
    if ($Container) { $definition.container = $Container }
    if ($Since) { $definition.since = $Since }
    @{ $Name = $definition } | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath (Join-Path $Path "$File.json") -Encoding utf8
}

try {
    [void] [System.IO.Directory]::CreateDirectory($redisPath)
    [void] [System.IO.Directory]::CreateDirectory($valkeyPath)
    Write-CommandFixture $redisPath 'get' 'GET' @('READONLY', 'FAST') '' 'string' '1.0.0'
    Write-CommandFixture $valkeyPath 'get' 'GET' @('readonly') '' 'string' '1.0.0'
    Write-CommandFixture $redisPath 'set' 'SET' @('WRITE') '' 'string' '1.0.0'
    Write-CommandFixture $redisPath 'conflict' 'CONFLICT' @('READONLY')
    Write-CommandFixture $valkeyPath 'conflict' 'CONFLICT' @('WRITE')
    Write-CommandFixture $redisPath 'missing' 'MISSING' @('READONLY')
    Write-CommandFixture $valkeyPath 'missing' 'MISSING' $null
    Write-CommandFixture $redisPath 'empty' 'EMPTY' @()
    Write-CommandFixture $redisPath 'contradiction' 'CONTRADICTION' @('READONLY', 'WRITE')
    Write-CommandFixture $redisPath 'duplicate-read' 'DUPLICATE' @('READONLY')
    Write-CommandFixture $redisPath 'duplicate-write' 'DUPLICATE' @('WRITE')
    Write-CommandFixture $redisPath 'invented-ro' 'INVENTED_RO' @('FAST')
    Write-CommandFixture $redisPath 'subcommand' 'GET' @('READONLY') 'CUSTOM'
    # The manual list repeats VCARD for Redis. The module audits cover commands absent from core metadata.
    Write-CommandFixture $redisPath 'vcard' 'VCARD' @('READONLY')
    Write-CommandFixture $redisPath 'slot-stats' 'SLOT-STATS' @('WRITE') 'CLUSTER'
    Write-CommandFixture $redisPath 'touch' 'TOUCH' @('READONLY')
    Write-CommandFixture $redisPath 'incr' 'INCR' @('WRITE')
    Write-CommandFixture $redisPath 'script-ro' 'EVAL_RO' @('READONLY')
    Write-CommandFixture $redisPath 'consuming-cursor' 'READ' @('READONLY') 'FT.CURSOR'
    Write-CommandFixture $redisPath 'setnx' 'SETNX' @('WRITE')
    Write-CommandFixture $redisPath 'hset' 'HSET' @('WRITE') '' 'hash' '2.0.0'
    Write-CommandFixture $valkeyPath 'hset' 'HSET' @('WRITE') '' 'hash'
    Write-CommandFixture $redisPath 'zadd' 'ZADD' @('WRITE')
    Write-CommandFixture $valkeyPath 'phscan' 'PHSCAN' @('READONLY') '' 'pathhash'
    Write-CommandFixture $valkeyPath 'acl-digest' 'DIGEST' @('ADMIN') 'ACL' 'server'
    Write-CommandFixture $valkeyPath 'acl-setrole' 'SETROLE' @('ADMIN') 'ACL' 'server'
    Write-CommandFixture $valkeyPath 'config-info' 'INFO' @('ADMIN') 'CONFIG' 'server'
    foreach ($name in @('SCAN', 'HSCAN', 'SSCAN', 'ZSCAN', 'ARSCAN')) {
        Write-CommandFixture $redisPath $name $name @('READONLY')
    }

    $generator = Join-Path $PSScriptRoot '../tools/Generate-CommandCatalog.ps1'
    & $generator -RedisCommandPath $redisPath -ValkeyCommandPath $valkeyPath -OutputPath $outputPath -VersionOutputPath $versionOutputPath
    $first = [System.IO.File]::ReadAllText($outputPath)
    $firstVersions = [System.IO.File]::ReadAllText($versionOutputPath)
    & $generator -RedisCommandPath $redisPath -ValkeyCommandPath $valkeyPath -OutputPath $outputPath -VersionOutputPath $versionOutputPath
    if ($first -cne [System.IO.File]::ReadAllText($outputPath) -or
        $firstVersions -cne [System.IO.File]::ReadAllText($versionOutputPath)) {
        throw 'Catalog generation is not reproducible.'
    }
    # A provider that lists a command without a release must not read as missing from that server.
    $introductionExpectations = @{
        GET = 'new("1.0.0", "7.2.5")'; SET = 'new("1.0.0", null)'; DELEX = 'new(null, "9.2.0")'
        PHPATHSCAN = 'new(null, "9.2.0")'
    }
    foreach ($entry in $introductionExpectations.GetEnumerator()) {
        if (-not $firstVersions.Contains('["' + $entry.Key + '"] = ' + $entry.Value + ',')) {
            throw "Incorrect command introduction for $($entry.Key)."
        }
    }
    foreach ($command in @('HSET', 'MISSING', 'JSON.GET', 'CLIENT MAINT_NOTIFICATIONS')) {
        if ($firstVersions.Contains('["' + $command + '"] = ')) {
            throw "Command introduction must be omitted without a release for every core provider: $command."
        }
    }

    $expected = @{
        GET = $true; SET = $false; CONFLICT = $false; MISSING = $false; EMPTY = $false
        CONTRADICTION = $false; DUPLICATE = $false; INVENTED_RO = $false
        'CUSTOM GET' = $true; VCARD = $true; 'JSON.GET' = $true; 'TS.GET' = $true
        'JSON.MGET' = $false; 'TS.MGET' = $false
        'BF.EXISTS' = $false; 'KEYDB.NHGET' = $false
    }
    foreach ($entry in $expected.GetEnumerator()) {
        $pattern = '(?m)^\s*public static readonly RespireCommand \w+ = new\("' +
            [regex]::Escape($entry.Key) + '", (?<arguments>[^;]+)\);\r?$'
        $declarations = [regex]::Matches($first, $pattern)
        if ($declarations.Count -ne 1) { throw "Expected one descriptor for $($entry.Key)." }
        $isReadOnly = $declarations[0].Groups['arguments'].Value.Contains('isReadOnly: true')
        if ($isReadOnly -ne $entry.Value) { throw "Incorrect read-only metadata for $($entry.Key)." }
        $readEntry = '["' + $entry.Key + '"] = (ReadCommandKind.Read, -1),'
        if ($first.Contains($readEntry) -ne $entry.Value) {
            throw "Incorrect shared read classification for $($entry.Key)."
        }
    }
    $retryExpectations = @{
        GET = 'ReadOnly'; SET = 'WriteAccumulating'; INCR = 'WriteAccumulating'
        SETNX = 'WriteChecked'; HSET = 'WriteLastWins'; ZADD = 'WriteAccumulating'
        CONFLICT = 'Never'; MISSING = 'Never'; EMPTY = 'Never'; CONTRADICTION = 'Never'
        DUPLICATE = 'Never'; INVENTED_RO = 'Never'; 'CUSTOM GET' = 'ReadOnly'
        'EVAL_RO' = 'Never'; 'FT.CURSOR READ' = 'Never'; 'JSON.GET' = 'ReadOnly'
        'PHSCAN' = 'ReadOnly'; 'PHPATHSCAN' = 'ReadOnly'; 'ACL DIGEST' = 'Connection'; 'ACL SETROLE' = 'ServerAdmin'
        'CONFIG INFO' = 'Connection'
    }
    foreach ($entry in $retryExpectations.GetEnumerator()) {
        $pattern = '(?m)^\s*public static readonly RespireCommand \w+ = new\("' +
            [regex]::Escape($entry.Key) + '", (?<arguments>[^;]+)\);\r?$'
        $declarations = [regex]::Matches($first, $pattern)
        if ($declarations.Count -ne 1) { throw "Expected one descriptor for $($entry.Key)." }
        if (-not $declarations[0].Groups['arguments'].Value.Contains("retryCategory: RespireCommandRetryCategory.$($entry.Value)")) {
            throw "Incorrect retry category for $($entry.Key)."
        }
        $independentEntry = '["' + $entry.Key + '"] = RespireCommandRetryCategory.' + $entry.Value + ','
        if (-not $first.Contains($independentEntry)) {
            throw "Independent retry category table differs for $($entry.Key)."
        }
    }
    $retryTable = [regex]::Match($first,
        '(?s)internal static class CommandRetryCategoryMetadata\s*\{(?<body>.*?)\n\}')
    if (-not $retryTable.Success) { throw 'Missing independent retry category table.' }
    foreach ($forbidden in @('s_all', 'RespireCommands.', 'new RespireCommand', 'CommandCacheMutationMetadata')) {
        if ($retryTable.Groups['body'].Value.Contains($forbidden)) {
            throw "Retry category table depends on another classification or descriptor initialization: $forbidden."
        }
    }
    $descriptorCount = [regex]::Matches($first, 'public static readonly RespireCommand ').Count
    $categoryCount = [regex]::Matches($retryTable.Groups['body'].Value,
        '\["[^"]+"\] = RespireCommandRetryCategory\.').Count
    if ($descriptorCount -ne $categoryCount) { throw 'Every descriptor must have an explicit retry category.' }
    if ($first.Contains('["TOUCH"] = (ReadCommandKind.')) { throw 'TOUCH must remain primary-only.' }
    $cacheTable = [regex]::Match($first, '(?s)internal static class CommandCacheMutationMetadata\s*\{(?<body>.*?)\n\}\s*/// <summary>Audited replica-read')
    if (-not $cacheTable.Success) { throw 'Missing independent cache mutation table.' }
    foreach ($forbidden in @('s_all', 'RespireCommands.', 'new RespireCommand')) {
        if ($cacheTable.Groups['body'].Value.Contains($forbidden)) {
            throw "Cache mutation table depends on descriptor initialization: $forbidden."
        }
    }
    $cursorIndices = @{ SCAN = 0; HSCAN = 1; SSCAN = 1; ZSCAN = 1; PHSCAN = 2; PHPATHSCAN = 1; ARSCAN = -1 }
    foreach ($entry in $cursorIndices.GetEnumerator()) {
        $declaration = '["' + $entry.Key + '"] = (ReadCommandKind.CursorRead, ' + $entry.Value + '),'
        if (-not $first.Contains($declaration)) { throw "Incorrect cursor classification for $($entry.Key)." }
    }
    $mutationExpectations = @{
        GET = 'ReadOnly'; SET = 'Mutation'; 'JSON.GET' = 'ReadOnly'; 'BF.EXISTS' = 'ReadOnly'
        'KEYDB.NHGET' = 'Mutation'; 'CLUSTER SLOT-STATS' = 'ReadOnly'; 'PHPATHSCAN' = 'ReadOnly'
        'FT.CONFIG GET' = 'ReadOnly'; 'FT.CONFIG SET' = 'Mutation'
        'ACL DIGEST' = 'ReadOnly'; 'ACL SETROLE' = 'Mutation'; 'CONFIG INFO' = 'ReadOnly'
    }
    foreach ($entry in $mutationExpectations.GetEnumerator()) {
        $pattern = '(?m)^\s*public static readonly RespireCommand \w+ = new\("' +
            [regex]::Escape($entry.Key) + '", (?<arguments>[^;]+)\);\r?$'
        $declarations = [regex]::Matches($first, $pattern)
        if ($declarations.Count -ne 1) { throw "Expected one descriptor for $($entry.Key)." }
        if (-not $declarations[0].Groups['arguments'].Value.Contains("RespireCacheMutation.$($entry.Value)")) {
            throw "Incorrect cache mutation metadata for $($entry.Key)."
        }
        $independentEntry = 'mutations["' + $entry.Key + '"] = RespireCacheMutation.' + $entry.Value + ';'
        if (-not $cacheTable.Groups['body'].Value.Contains($independentEntry)) {
            throw "Independent cache mutation table differs for $($entry.Key)."
        }
    }
    $frames = [regex]::Matches($first,
        'internal static ReadOnlySpan<byte> (?<option>[A-Z0-9]+) => "\$(?<length>\d+)\\r\\n(?<payload>[A-Z0-9]+)\\r\\n"u8;')
    foreach ($frame in $frames) {
        $option = $frame.Groups['option'].Value
        $payload = $frame.Groups['payload'].Value
        if ($option -cne $payload -or [int] $frame.Groups['length'].Value -ne $payload.Length) {
            throw "Invalid pre-encoded option frame: $option."
        }
    }
    foreach ($requiredOption in @('PX', 'WITHSCORES', 'REV')) {
        if ($requiredOption -notin @($frames | ForEach-Object { $_.Groups['option'].Value })) {
            throw "Missing pre-encoded option frame: $requiredOption."
        }
    }
    # A manual module read audit must not override contradictory authoritative WRITE metadata.
    Write-CommandFixture $valkeyPath 'json-get-write' 'JSON.GET' @('READONLY', 'WRITE') '' 'json'
    Write-CommandFixture $valkeyPath 'ts-get-unknown' 'TS.GET' $null '' 'timeseries'
    & $generator -RedisCommandPath $redisPath -ValkeyCommandPath $valkeyPath -OutputPath $outputPath -VersionOutputPath $versionOutputPath
    $conflictingModule = [System.IO.File]::ReadAllText($outputPath)
    if (-not $conflictingModule.Contains('["JSON.GET"] = RespireCommandRetryCategory.Never,')) {
        throw 'Manual retry read audit overrides authoritative WRITE metadata.'
    }
    foreach ($command in @('JSON.GET', 'TS.GET')) {
        if ($conflictingModule.Contains('["' + $command + '"] = (ReadCommandKind.Read, -1),')) {
            throw "Replica read audit overrides conflicting or missing metadata for $command."
        }
    }
    Write-Host 'Command catalog generation, retry audit and fixed-frame checks passed.'
}
finally {
    $resolvedRoot = [System.IO.Path]::GetFullPath($fixtureRoot)
    $tempRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd('/', '\') +
        [System.IO.Path]::DirectorySeparatorChar
    if (-not $resolvedRoot.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to remove a fixture directory outside the temporary directory.'
    }
    if (Test-Path -LiteralPath $resolvedRoot) {
        Remove-Item -LiteralPath $resolvedRoot -Recurse -Force
    }
}

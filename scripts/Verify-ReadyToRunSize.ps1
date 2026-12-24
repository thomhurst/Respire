#!/usr/bin/env pwsh
<#
.SYNOPSIS
Publishes a minimal application with ReadyToRun and fails when Respire.dll is too large.

.DESCRIPTION
The application is generated under artifacts/, references src/Respire and is published for
linux-x64 on net11.0. Publishing compiles for Linux on any operating system, so the result does not
depend on where you run it. Needs PowerShell 7 and the .NET 11 SDK.
Use -UseAgentGuard for local agent validation.

.EXAMPLE
pwsh scripts/Verify-ReadyToRunSize.ps1
#>
[CmdletBinding()]
param(
    # About 14% above the 39.5 MB measured with SDK 11.0.101, which leaves room for new commands.
    # Raise it only when the growth is understood and accepted.
    [ValidateRange(1, [long]::MaxValue)]
    [long]$LimitBytes = 45000000,

    [switch]$UseAgentGuard
)

$ErrorActionPreference = 'Stop'

function Format-Size([long]$Bytes) {
    return [string]::Format([cultureinfo]::InvariantCulture, '{0:F1} MB ({1:N0} bytes)', ($Bytes / 1e6), $Bytes)
}

$repositoryRoot = Split-Path $PSScriptRoot -Parent
$work = Join-Path $repositoryRoot 'artifacts/ready-to-run-size'
if (Test-Path -LiteralPath $work) {
    Remove-Item -LiteralPath $work -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $work | Out-Null

# Stop directory-based imports here: the application must not inherit repository build settings.
foreach ($file in @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props')) {
    [IO.File]::WriteAllText((Join-Path $work $file), '<Project />')
}
$project = Join-Path $work 'ReadyToRunSize.csproj'
[IO.File]::WriteAllText($project, @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <RuntimeIdentifier>linux-x64</RuntimeIdentifier>
    <SelfContained>false</SelfContained>
    <PublishReadyToRun>true</PublishReadyToRun>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../../src/Respire/Respire.csproj" />
  </ItemGroup>
</Project>
'@)
[IO.File]::WriteAllText((Join-Path $work 'Program.cs'),
    'System.Console.WriteLine(typeof(Respire.RespireClient).FullName);')

$publish = Join-Path $work 'publish'
$arguments = @('publish', $project, '-c', 'Release', '-o', $publish, '-p:RunAnalyzers=false')
# global.json is resolved from the working directory, so publish from the repository.
Push-Location $repositoryRoot
try {
    if ($UseAgentGuard) {
        & (Join-Path $PSScriptRoot 'Invoke-AgentDotNet.ps1') -SingleNode -Verbose -DotNetArguments $arguments
    }
    else {
        & dotnet @arguments
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Publishing the ReadyToRun application failed with exit code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}

$size = (Get-Item -LiteralPath (Join-Path $publish 'Respire.dll')).Length
$ilSize = (Get-Item -LiteralPath (Join-Path $work 'bin/Release/net11.0/linux-x64/Respire.dll')).Length

# An assembly that was not compiled ahead of time would always pass the limit.
if ($size -le $ilSize) {
    throw "The published Respire.dll is $(Format-Size $size), no larger than the ordinary build. ReadyToRun did not compile it, so this check measured nothing."
}

$summary = "ReadyToRun Respire.dll (net11.0, linux-x64): $(Format-Size $size). Limit: $(Format-Size $LimitBytes). Without ReadyToRun: $(Format-Size $ilSize)."
Write-Host $summary
if ($env:GITHUB_STEP_SUMMARY) {
    Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $summary
}

if ($size -gt $LimitBytes) {
    $message = "ReadyToRun Respire.dll is $(Format-Size $size), over the limit of $(Format-Size $LimitBytes). " +
        'The likely cause is a struct that wraps a command and goes back through the generic send methods: ' +
        'the compiler then produces the whole send path again for every command and wrapper. ' +
        'Hide the wrapped command type before sending it again. See "ReadyToRun image size" in CONTRIBUTING.md.'
    if ($env:GITHUB_ACTIONS -eq 'true') {
        Write-Host "::error title=ReadyToRun image too large::$message"
    }
    throw $message
}

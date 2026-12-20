#requires -Version 7.2
# Offline only. Exercise the real script against synthetic metadata and tiny text payloads.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Use-Workspace.ps1"
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1" -Force

function Invoke-CinemaReleaseFixture {
    if ($args[0] -ne 'release' -or $args[2] -ne $sampleTag) { throw 'Unexpected release command.' }
    if ($args[1] -eq 'view') {
        if (($args[-1] -join ',') -notmatch 'isDraft') { throw 'The draft status was not requested.' }
        return $sampleMetadata
    }
    if ($args[1] -ne 'download') { throw 'Unexpected release operation.' }
    $folder = [IO.Path]::GetFullPath($args[[array]::IndexOf($args,'--dir')+1])
    $filename = $args[[array]::IndexOf($args,'--pattern')+1]
    if ([IO.Path]::GetDirectoryName($folder) -ne $sampleDestination -or !$sampleBytes.ContainsKey($filename)) {
        throw 'Unexpected download path.'
    }
    [IO.File]::WriteAllBytes((Join-Path $folder $filename), $sampleBytes[$filename])
}

function Test-CinemaArchiveCase([string]$Name,[string]$Version,[bool]$Draft,[bool]$RemoteFull,
        [string]$Change = '',[string]$ExpectedError = '',[switch]$BaselineOnly) {
    $sampleTag = "v$Version"
    $sampleDestination = Join-Path $run.Path $Name
    $sampleBytes = @{}
    $names = @("TV-$Version-win-x64-portable.zip", "TV-Setup-$Version-x64.exe")
    if ($Change -eq 'incremental') { $names += "TV-Update-$Version-from-1.0.0-x64.exe" }
    foreach ($packageName in $names) {
        $bytes = [Text.Encoding]::UTF8.GetBytes("test data for $packageName")
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
        $sampleBytes[$packageName] = $bytes
        $sampleBytes["$packageName.sha256"] = [Text.Encoding]::ASCII.GetBytes("$hash  $packageName")
    }
    $assets = @(foreach ($key in $sampleBytes.Keys) {
        $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($sampleBytes[$key])).ToLowerInvariant()
        @{ name=$key; state='uploaded'; size=$sampleBytes[$key].Length; digest="sha256:$digest" }
    })
    switch ($Change) {
        extra { $assets += @{ name='extra.sha256'; size=1; state='uploaded' } }
        duplicate { $assets += $assets[0] }
        incomplete { $assets[0].state = 'starter' }
        empty { $assets[0].size = 0 }
        case { $assets[0].name = $assets[0].name.ToUpperInvariant() }
        corrupt { $sampleBytes[$names[0]] = [byte[]]@(0) }
    }
    $body = if ($RemoteFull) { $marker } else { 'Ordinary notes' }
    $sampleMetadata = @{ body=$body; isDraft=$Draft; assets=$assets } | ConvertTo-Json -Depth 5
    $LASTEXITCODE = 0
    $errorText = ''
    try {
        & $reader -Tag $sampleTag -Repository 'fixture/isolated' -Destination $sampleDestination -BaselineOnly:$BaselineOnly 6>$null
    } catch { $errorText = $_.Exception.Message }
    if ($ExpectedError) {
        if (!$errorText.Contains($ExpectedError)) { throw "Expected $ExpectedError in $Name, got [$errorText]" }
        if ($Change -ne 'corrupt' -and (Test-Path -LiteralPath $sampleDestination)) { throw "Late rejection in $Name." }
    } else {
        if ($errorText) { throw "Unexpected failure in $Name, got [$errorText]" }
        $files = @(Get-ChildItem -LiteralPath $sampleDestination -File)
        if ($files.Count -ne 2 * $names.Count) { throw "Incomplete download in $Name." }
    }
    if ((Test-Path -LiteralPath $sampleDestination) -and
        @(Get-ChildItem -LiteralPath $sampleDestination -Directory -Force).Count) { throw "Staging residue in $Name." }
    $script:checks++
}

$checks = 0
$previous = $env:TV_DATA_ROOT
$toolPath = $env:PATH
$run = New-CinemaTestRun -Purpose 'release-archive'
try {
    $env:TV_DATA_ROOT = (New-Item -ItemType Directory -Path (Join-Path $run.Path 'profile')).FullName
    $scripts = (New-Item -ItemType Directory -Path (Join-Path $run.Path 'scripts')).FullName
    $notes = (New-Item -ItemType Directory -Path (Join-Path $run.Path 'docs/releases') -Force).FullName
    $reader = (Copy-Item -LiteralPath "$PSScriptRoot/archive-release.ps1" -Destination $scripts -PassThru).FullName
    Set-Content -LiteralPath (Join-Path $run.Path 'Directory.Build.props') -Value '<Project><PropertyGroup><Version>9.7.3</Version></PropertyGroup></Project>'
    $marker = '<!-- [FORCE-FULL-UPDATE] -->'
    foreach ($ver in '9.7.3','9.7.2') { Set-Content -LiteralPath (Join-Path $notes "release-$ver.md") -Value $marker }
    Set-Alias -Scope Local -Name gh -Value Invoke-CinemaReleaseFixture
    # The nested script has no network CLI to fall back to if the alias disappears.
    $env:PATH = $scripts
    if ((Get-Command gh).ResolvedCommand.Name -ne 'Invoke-CinemaReleaseFixture') { throw 'Offline release fixture missing.' }
    Test-CinemaArchiveCase current 9.7.3 $false $true
    Test-CinemaArchiveCase draft 9.7.3 $true $true
    Test-CinemaArchiveCase missing 9.7.3 $false $false '' 'remote full-update marker'
    Test-CinemaArchiveCase pending 9.7.2 $true $false '' 'remote full-update marker'
    foreach ($mode in 'extra','duplicate','incomplete','empty','case') {
        Test-CinemaArchiveCase $mode 9.7.3 $false $true $mode 'exactly the four'
    }
    Test-CinemaArchiveCase unexpected 9.7.3 $true $true incremental 'incremental packages'
    Test-CinemaArchiveCase remoteOnly 9.7.1 $true $true extra 'exactly the four'
    Test-CinemaArchiveCase ordinary 9.7.1 $false $false incremental
    Test-CinemaArchiveCase ordinaryDraft 9.7.1 $true $false incremental
    Test-CinemaArchiveCase legacy 9.7.2 $false $false extra
    Test-CinemaArchiveCase baseline 9.7.3 $false $false extra -BaselineOnly
    Test-CinemaArchiveCase hash 9.7.3 $true $true corrupt 'SHA-256 mismatch'
    Write-Output "PASS $checks offline release archive checks"
} finally {
    $env:PATH = $toolPath
    $env:TV_DATA_ROOT = $previous
    Close-CinemaTestRun -Run $run
}

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallerPath,
    [Parameter(Mandatory)][string]$BasePortableZip,
    [Parameter(Mandatory)][string]$TargetPortableZip,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$BaseInstallerPath,
    [switch]$KeepArtifacts
)

$ErrorActionPreference = 'Stop'
$outputBase = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
# Never recursively delete a caller-owned output directory; keep every disposable artifact in our own GUID child.
$output = (New-Item -ItemType Directory -Path (Join-Path $outputBase ([guid]::NewGuid().ToString('N')))).FullName
. (Join-Path $PSScriptRoot 'InstallerTestRegistry.ps1')
$snapshot = New-InstallerSnapshot $output (-not $BaseInstallerPath)
$previousRoot = $env:TV_DATA_ROOT
$env:TV_DATA_ROOT = Join-Path $output 'profile'

function Invoke-SilentInstaller($path, $directory, $log) {
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS', '/MERGETASKS="!desktopicon"',
        "/DIR=`"$directory`"", "/LOG=`"$log`"")
    if (-not $BaseInstallerPath) { $arguments += @('/NOCLOSEAPPLICATIONS', '/NORELAUNCH') }
    $setup = Start-Process -FilePath (Resolve-Path -LiteralPath $path).Path -ArgumentList $arguments -WindowStyle Hidden -PassThru
    if (-not $setup.WaitForExit(180000)) {
        $setup.Kill($true)
        throw "Installer timed out. $log"
    }
    if ($setup.ExitCode -ne 0) {
        Get-Content -LiteralPath $log -Tail 25 -ErrorAction SilentlyContinue
        throw "Installer exited with code $($setup.ExitCode). $log"
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
function Get-FastSha256([string]$FilePath) {
    $stream = [IO.File]::OpenRead($FilePath)
    try { return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
}

$passed = $false
try {
    $expected = Join-Path $output 'target'
    [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $TargetPortableZip).Path, $expected)
    $expectedPaths = @(Get-ChildItem -LiteralPath $expected -Recurse -File)
    $expectedHashes = @{}
    foreach ($file in $expectedPaths) {
        $expectedHashes[$file.FullName.Substring($expected.Length + 1)] = Get-FastSha256 $file.FullName
    }

    $modes = @('portable')
    if ($BaseInstallerPath) { $modes += 'installed' }
    foreach ($mode in $modes) {
        $destination = Join-Path $output "$mode 升级"
        if ($mode -eq 'installed') {
            Invoke-SilentInstaller $BaseInstallerPath $destination (Join-Path $output 'base-installed.log')
        } else {
            [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $BasePortableZip).Path, $destination)
        }
        $baselineFiles = @(Get-ChildItem -LiteralPath $destination -Recurse -File)
        $userFile = Join-Path $destination 'user-created.txt'
        [IO.File]::WriteAllText($userFile,'保留用户文件')
        $userHash = Get-FastSha256 $userFile
        Invoke-SilentInstaller $InstallerPath $destination (Join-Path $output "incremental-$mode.log")
        if ((Get-FastSha256 $userFile) -ne $userHash) { throw "$mode upgrade modified an unmanaged file." }
        $hasUninstaller = Test-Path -LiteralPath (Join-Path $destination 'unins000.exe')
        if ($hasUninstaller -ne ($mode -eq 'installed')) { throw "$mode upgrade changed installation type." }
        foreach ($relative in $expectedHashes.Keys) {
            $path = Join-Path $destination $relative
            if ((Get-FastSha256 $path) -ne $expectedHashes[$relative]) {
                throw "$mode upgrade installed a different copy of $relative."
            }
        }
        foreach ($file in $baselineFiles) {
            $relative = $file.FullName.Substring($destination.Length + 1)
            if (!$expectedHashes.ContainsKey($relative) -and $relative -notmatch '^unins\d+\.' -and
                (Test-Path -LiteralPath $file.FullName)) { throw "$mode upgrade left obsolete file $relative." }
        }
        Write-Host "$mode incremental upgrade verified against $($expectedHashes.Count) portable files."
    }
    $passed = $true
}
finally {
    $env:TV_DATA_ROOT = $previousRoot
    Complete-InstallerSnapshot $snapshot
    if ($passed -and -not $KeepArtifacts) {
        Remove-InstallerTestDirectory $output $OutputDirectory
    }
}

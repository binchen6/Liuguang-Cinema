#requires -Version 7.2
[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [string]$OutDir = 'artifacts/winui-qa',
    [switch]$NoRestore
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. "$PSScriptRoot/Use-Workspace.ps1"
$resolved = if ([IO.Path]::IsPathRooted($OutDir)) {
    [IO.Path]::GetFullPath($OutDir)
} else {
    [IO.Path]::GetFullPath((Join-Path $root $OutDir))
}
# Ensure trailing backslash so WinUI XBF outputs never concatenate into sibling names (e.g. winui-qaApp.xbf).
if (-not $resolved.EndsWith('\')) { $resolved += '\' }
$project = Join-Path $root 'src/TV/TV.csproj'
$arguments = @('build',$project,'-c',$Configuration,'-p:Platform=x64',"-p:OutDir=$resolved")
if ($NoRestore) { $arguments += '--no-restore' }
& dotnet @arguments
if ($LASTEXITCODE -ne 0) { throw "WinUI QA build failed with exit code $LASTEXITCODE." }
Write-Host "Built WinUI QA output at $resolved"

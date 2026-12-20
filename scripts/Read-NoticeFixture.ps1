#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$Profile,
    [Parameter(Mandatory)][ValidateSet('Accept')][string]$Decision
)

# Only a temporary profile owned by the current release-regression runner.
# Exercise the same dialogs as a fresh install. No copied receipt, arguments
# to skip reading, or special application settings are involved.
$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$exe = (Get-Item -LiteralPath (Join-Path $app 'TV.exe')).FullName
$root = [IO.Path]::GetFullPath($Profile)
$area = [IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/runs'))
$run = [IO.Path]::GetDirectoryName($root)
if (!$env:TV_DATA_ROOT -or [IO.Path]::GetFullPath($env:TV_DATA_ROOT) -ine $root -or
    [IO.Path]::GetFileName($root) -ine 'profile' -or
    [IO.Path]::GetDirectoryName($run) -ine $area -or
    [IO.Path]::GetFileName($run) -cnotmatch '^release-[a-f0-9]{32}$' -or
    !(Test-Path -LiteralPath (Join-Path $run '.cinema-run') -PathType Leaf)) {
    throw 'Widget UI verification requires the active release regression workspace.'
}
foreach ($folder in @($area,$run,$root)) {
    if ((Test-Path -LiteralPath $folder) -and
        ((Get-Item -Force -LiteralPath $folder).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Refusing to open a linked test directory.'
    }
}
if (Test-Path -LiteralPath (Join-Path $root 'notice-choice.dat')) { return }
if ((Test-Path -LiteralPath $root) -and (Get-ChildItem -LiteralPath $root -Force | Select-Object -First 1)) {
    throw 'Only a fresh, empty test profile may be used for widget UI verification.'
}
$start = [Diagnostics.ProcessStartInfo]::new($exe)
$start.WorkingDirectory = $app
$start.UseShellExecute = $false
$start.Environment['TV_DATA_ROOT'] = $root
$process = [Diagnostics.Process]::Start($start)
try {
    & "$PSScriptRoot/Invoke-NoticeUi.ps1" -Process $process -Profile $root -Decision $Decision
    $log = Join-Path $root 'diagnostic.log'
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        if ($process.HasExited) { throw 'The widget test window closed before startup.' }
        $content = [string](Get-Content -LiteralPath $log -Raw -Encoding UTF8 -ErrorAction SilentlyContinue)
        if ($content.Contains('Window activated') -and $content.Contains('NavigateCore tag=vod prev=')) { break }
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Widget verification could not activate the main window.' }
        Start-Sleep -Milliseconds 150
    } while ($true)
    $process.Refresh()
    if (!$process.CloseMainWindow()) { throw 'The widget test window could not be closed.' }
    if (!$process.WaitForExit(500)) {
        & "$PSScriptRoot/Invoke-NoticeUi.ps1" -Process $process -Profile $root -Decision ExitMain
    }
    if (!$process.WaitForExit(20000) -or $process.ExitCode -ne 0) { throw 'The widget test app did not exit cleanly.' }
} finally {
    try {
        if (!$process.HasExited -and $process.StartInfo.Environment['TV_DATA_ROOT'] -ieq $root) {
            $process.Kill()
            if (!$process.WaitForExit(5000)) { throw 'The isolated widget test app could not be stopped.' }
        }
    } finally { $process.Dispose() }
}

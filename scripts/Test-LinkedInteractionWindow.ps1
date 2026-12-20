#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [switch]$VerifyExpiry
)

# The only peer is the QA process itself, connected over pinned loopback TLS.
# Do not ask another process to stop if TCP 41765 is already occupied.
$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$binary = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes((Join-Path $app 'TV.dll')))
if (!$binary.Contains('ExerciseWindowPlaybackAsync') -or !$binary.Contains('CheckLinkedInteractionAsync')) {
    throw 'Use a separate WinUIPlaybackQA build containing the linked interaction check.'
}
$binary = $null
if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
    Where-Object { $_.Port -eq 41765 -and $_.Address.ToString() -in '0.0.0.0','::','127.0.0.1' }) {
    throw 'The site-link loopback port is occupied. Existing sessions were left untouched.'
}
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1" -Force
. "$PSScriptRoot/Copy-WinUIFixture.ps1"
$run = New-CinemaTestRun -Purpose 'linked-ui'
try {
    $root = (New-Item -ItemType Directory -Path (Join-Path $run.Path 'profile')).FullName
    New-Item -ItemType File -Path (Join-Path $root 'winui-qa.fixture') | Out-Null
    foreach ($library in 'SQLitePCLRaw.core','SQLitePCLRaw.provider.e_sqlite3','SQLitePCLRaw.batteries_v2','Microsoft.Data.Sqlite') {
        [void][Reflection.Assembly]::LoadFrom((Join-Path $app "$library.dll"))
    }
    [SQLitePCL.Batteries_V2]::Init()
    $builder = [Microsoft.Data.Sqlite.SqliteConnectionStringBuilder]::new()
    $builder.DataSource = Join-Path $root 'tv.db'
    $builder.Pooling = $false
    $db = [Microsoft.Data.Sqlite.SqliteConnection]::new($builder.ConnectionString)
    try {
        $db.Open()
        $cmd = $db.CreateCommand()
        try {
            $cmd.CommandText = @'
CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
INSERT INTO settings VALUES ('updates.autoCheck','false'), ('source.autoRefresh','false'), ('vod.recommendations','0');
'@
            [void]$cmd.ExecuteNonQuery()
        } finally { $cmd.Dispose() }
    } finally { $db.Dispose() }

    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $app 'TV.exe'))
    $start.WorkingDirectory = $app
    $start.UseShellExecute = $false
    $start.Environment['TV_DATA_ROOT'] = $root
    $start.Environment['TV_QA_SITE'] = if ($VerifyExpiry) { 'LinkedInteractionExpiry' } else { 'LinkedInteraction' }
    $process = [Diagnostics.Process]::Start($start)
    try {
        & "$PSScriptRoot/Invoke-NoticeUi.ps1" -Process $process -Profile $root -Decision Accept
        $timeout = if ($VerifyExpiry) { 420000 } else { 165000 }
        if (!$process.WaitForExit($timeout)) { throw 'The isolated linked UI check timed out.' }
        if ($process.ExitCode -ne 0) { throw "The linked UI process exited with code $($process.ExitCode)." }
    } finally { Close-WinUIFixtureProcess -Process $process -Root $root }

    $log = Get-Content -LiteralPath (Join-Path $root 'diagnostic.log') -Raw -Encoding UTF8
    $events = @(Get-Content -LiteralPath (Join-Path $root 'window.jsonl') -Encoding UTF8 | ForEach-Object { $_ | ConvertFrom-Json })
    $expected = @('startup','tls','home','catalog','private','form','dropdown','cancel','submit',
        'qr','replace','terminal','close','revoke','reconnect')
    if ($VerifyExpiry) { $expected += 'expiry' }
    $expected += 'privacy'
    $checks = @($events | Where-Object { $_.passed } | ForEach-Object { $_.passed })
    foreach ($row in $events) {
        if ($row.failed -and $row.failed -cmatch '^[a-z]{1,20}$' -and $row.error -cmatch '^[A-Za-z0-9]{1,64}$') {
            throw "Linked UI failed at $($row.failed) ($($row.error), line $([int]$row.line)), after $($checks.Count) completed phases."
        }
    }
    if (($checks -join ',') -cne ($expected -join ',') -or !$events[-1].completed -or
        $events[-1].transport -cne 'loopback-tls' -or $events[-1].verifyExpiry -ne $VerifyExpiry.IsPresent -or
        $log -notmatch 'Shutdown completed' -or
        $log -match 'Shutdown watchdog|UnhandledException|手机站点交互显示失败|未处理异常|fixture-private-|fixture-qr-|fixture-next-|lgc-action:' -or
        (Test-Path -LiteralPath (Join-Path $root 'last-error.log'))) {
        throw 'Linked UI evidence, privacy or shutdown verification failed.'
    }
    if ($VerifyExpiry) {
        $expiry = @($events | Where-Object { $_.expiryMs })
        if ($expiry.Count -ne 1 -or $expiry[0].expiryMs -lt 240000) { throw 'Missing real-time expiry evidence.' }
        Write-Output "PASS Linked dialog cleared on the real expiry timer at $($expiry[0].expiryMs) ms."
    }
    Write-Output "PASS WinUI linked interaction with local TLS fixture ($($checks.Count) phases)."
    Write-Output ($checks -join ', ')
} finally { Close-CinemaTestRun -Run $run }

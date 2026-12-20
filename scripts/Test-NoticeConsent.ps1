#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [string]$Video
)

$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$exe = (Get-Item -LiteralPath (Join-Path $app 'TV.exe')).FullName
$ui = Join-Path $PSScriptRoot 'Invoke-NoticeUi.ps1'
Import-Module (Join-Path $PSScriptRoot 'WorkspaceStorage.psm1') -Force

function New-NoticeAudio([string]$Path) {
    # 8 seconds of silence. No endpoint or volume changes are necessary.
    $writer = [IO.BinaryWriter]::new([IO.File]::Open($Path,'CreateNew','Write','None'))
    try {
        $length = 8 * 44100
        $writer.Write([Text.Encoding]::ASCII.GetBytes('RIFF'))
        $writer.Write([int](36 + $length))
        $writer.Write([Text.Encoding]::ASCII.GetBytes('WAVEfmt '))
        $writer.Write([int]16)
        $writer.Write([int16]1)
        $writer.Write([int16]1)
        $writer.Write([int]22050)
        $writer.Write([int]44100)
        $writer.Write([int16]2)
        $writer.Write([int16]16)
        $writer.Write([Text.Encoding]::ASCII.GetBytes('data'))
        $writer.Write([int]$length)
        $writer.Write([byte[]]::new($length))
    } finally { $writer.Dispose() }
}

function Start-NoticeProcess([string]$File) {
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.WorkingDirectory = $app
    $start.UseShellExecute = $false
    $start.Environment['TV_DATA_ROOT'] = $profile
    if ($File) { $start.ArgumentList.Add($File) }
    $instance = [Diagnostics.Process]::Start($start)
    $created.Add($instance)
    return $instance
}

function Assert-OfflineWorkers {
    # The two internal process entry points run before the WinUI application.
    # The invalid magnet cannot start a torrent even if the policy regresses.
    foreach ($argument in '--widget-data','--torrent-metadata') {
        $start = [Diagnostics.ProcessStartInfo]::new($exe)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.WorkingDirectory = $run.Path
        $start.ArgumentList.Add($argument)
        $start.Environment['TV_DATA_ROOT'] = $profile
        $worker = [Diagnostics.Process]::Start($start)
        $created.Add($worker)
        $payload = if ($argument -eq '--widget-data') {
            @{
                Source = "async function check(){ await Widget.http.get('https://example.invalid/notice'); return [] }"
                Function = 'check'
                Parameters = '{}'
                Storage = '[]'
                TimeoutSeconds = 5
                Proxy = 'must-not-be-decoded-in-offline-mode'
            } | ConvertTo-Json -Compress
        } else { 'magnet:?dn=notice-test' }
        $bytes = [Text.Encoding]::UTF8.GetBytes($payload)
        $worker.StandardInput.BaseStream.Write($bytes,0,$bytes.Length)
        $worker.StandardInput.Close()
        $buffer = [IO.MemoryStream]::new()
        try {
            $read = $worker.StandardOutput.BaseStream.CopyToAsync($buffer)
            if (!$worker.WaitForExit(15000) -or !$read.Wait(3000)) { throw "$argument timed out." }
            if ($argument -eq '--widget-data') {
                $out = $buffer.ToArray()
                if ($worker.ExitCode -ne 0 -or $out.Length -lt 5 -or
                    [BitConverter]::ToInt32($out,0) -ne ($out.Length - 4) -or
                    ([Text.Encoding]::UTF8.GetString($out,4,$out.Length - 4) | ConvertFrom-Json).__failure -cne 'offline') {
                    throw 'The widget worker did not refuse network access before proxy resolution.'
                }
            } elseif ($worker.ExitCode -ne 4 -or $buffer.Length -ne 0) {
                throw 'The torrent worker did not refuse access before parsing metadata.'
            }
        } finally { $buffer.Dispose() }
    }
}

function New-NoticeLibrary([string]$Database,[string]$File) {
    if (Test-Path -LiteralPath $Database) { throw 'This fixture needs a new database.' }
    foreach ($name in 'SQLitePCLRaw.core','SQLitePCLRaw.provider.e_sqlite3','SQLitePCLRaw.batteries_v2','Microsoft.Data.Sqlite') {
        [void][Reflection.Assembly]::LoadFrom((Join-Path $app "$name.dll"))
    }
    [SQLitePCL.Batteries_V2]::Init()
    $builder = [Microsoft.Data.Sqlite.SqliteConnectionStringBuilder]::new()
    $builder.DataSource = $Database
    $builder.Pooling = $false
    $db = [Microsoft.Data.Sqlite.SqliteConnection]::new($builder.ConnectionString)
    try {
        $db.Open()
        $cmd = $db.CreateCommand()
        try {
            $cmd.CommandText = @'
CREATE TABLE downloads (path TEXT PRIMARY KEY COLLATE NOCASE, title TEXT NOT NULL, episode TEXT NOT NULL, added INTEGER NOT NULL);
CREATE TABLE local_files (path TEXT PRIMARY KEY COLLATE NOCASE, title TEXT NOT NULL, folder TEXT NOT NULL COLLATE NOCASE,
    size INTEGER NOT NULL, modified INTEGER NOT NULL, added INTEGER NOT NULL);
INSERT INTO downloads VALUES ($path,'离线回归','已下载',1);
INSERT INTO local_files VALUES ($path,'重复项目','',10,2,2);
INSERT INTO local_files VALUES ('https://example.invalid/video.mp4','远程项目','',1,1,1);
'@
            [void]$cmd.Parameters.AddWithValue('$path',$File)
            [void]$cmd.ExecuteNonQuery()
        } finally { $cmd.Dispose() }
    } finally { $db.Dispose() }
}

function Close-NoticeProcess([Diagnostics.Process]$Process,[switch]$Interrupt) {
    if ($Process.HasExited) { return }
    if ($Process.StartInfo.Environment['TV_DATA_ROOT'] -ine $profile -or
        $Process.StartInfo.FileName -ine $exe -or !$run.Lease.CanWrite) {
        throw 'Unrecognized process or closed workspace.'
    }
    $Process.Refresh()
    if ($Interrupt) { $Process.Kill() }
    else { [void]$Process.CloseMainWindow() }
    if (!$Process.WaitForExit(12000)) { throw 'The offline window did not close cleanly.' }
    if (!$Interrupt -and $Process.ExitCode -ne 0) { throw 'Closing the offline window failed.' }
}

function Read-NoticeLog {
    if (!(Test-Path -LiteralPath $log)) { return '' }
    return [string](Get-Content -LiteralPath $log -Raw -Encoding UTF8)
}

function Wait-NoticeEvent([Diagnostics.Process]$Process,[string]$Pattern,[int]$Count = 1) {
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    do {
        if ($Process.HasExited) { throw "The app exited before $Pattern." }
        if ([regex]::Matches((Read-NoticeLog),$Pattern).Count -ge $Count) { return }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Did not observe $Count occurrence(s) of $Pattern."
}

function Assert-OfflineStartup([string]$ExpectedLibraryHash) {
    $library = Join-Path $profile 'tv.db'
    $libraryExists = Test-Path -LiteralPath $library -PathType Leaf
    $changed = if ($ExpectedLibraryHash) {
        !$libraryExists -or (Get-FileHash -LiteralPath $library).Hash -cne $ExpectedLibraryHash
    } else { $libraryExists }
    if ((Read-NoticeLog) -match 'Application launch|Window activated|NavigateCore|启动数据库读取失败' -or
        $changed -or
        (Test-Path -LiteralPath (Join-Path $profile 'cache')) -or
        (Test-Path -LiteralPath (Join-Path $profile 'last-error.log'))) {
        throw 'An unread or declined profile started full services or recorded an unhandled error.'
    }
}

$run = New-CinemaTestRun -Purpose 'notice'
$created = [Collections.Generic.List[Diagnostics.Process]]::new()
try {
    $profile = (New-Item -ItemType Directory -Path (Join-Path $run.Path 'profile')).FullName
    $log = Join-Path $profile 'diagnostic.log'
    $record = Join-Path $profile 'notice-choice.dat'
    $marker = Join-Path $profile 'keep.fixture'
    [IO.File]::WriteAllText($marker,'preserve')
    $sample = Join-Path $run.Path '离线 播放.wav'
    $playback = 'Offline playback advancing 0x0'
    if ($Video) {
        $sample = (Get-Item -LiteralPath $Video).FullName
        $playback = 'Offline playback advancing [1-9]\d*x[1-9]\d*'
    } else { New-NoticeAudio $sample }

    $first = Start-NoticeProcess
    & $ui -Process $first -Profile $profile -Decision WaitDisclaimer
    $first.Refresh()
    $window = [Windows.Automation.AutomationElement]::FromHandle($first.MainWindowHandle)
    $visual = $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern)
    $visual.SetWindowVisualState([Windows.Automation.WindowVisualState]::Minimized)
    $minimizeBy = [DateTime]::UtcNow.AddSeconds(4)
    while ($visual.Current.WindowVisualState -ne [Windows.Automation.WindowVisualState]::Minimized) {
        if ([DateTime]::UtcNow -ge $minimizeBy) { throw 'The isolated reading window could not be minimized.' }
        Start-Sleep -Milliseconds 80
    }
    Start-Sleep -Milliseconds 5400
    $visual.SetWindowVisualState([Windows.Automation.WindowVisualState]::Normal)
    & $ui -Process $first -Profile $profile -Decision WaitDisclaimer
    Write-Output 'PASS Minimized time does not complete the reading countdown.'
    Close-NoticeProcess $first -Interrupt
    Assert-OfflineStartup
    if (Test-Path -LiteralPath $record) { throw 'Closing without acknowledgement saved a decision.' }

    $second = Start-NoticeProcess
    & $ui -Process $second -Profile $profile -Decision ReadDisclaimer
    Close-NoticeProcess $second -Interrupt
    Assert-OfflineStartup
    if (!(Test-Path -LiteralPath $record)) { throw 'The completed disclaimer was lost.' }

    $declined = Start-NoticeProcess
    & $ui -Process $declined -Profile $profile -Decision DeclineAgreement
    Wait-NoticeEvent $declined 'Offline window ready'
    $declinedHash = (Get-FileHash -LiteralPath $record).Hash
    Assert-OfflineStartup
    Assert-OfflineWorkers
    Write-Output 'PASS Widget and magnet workers reject network operations in the declined profile.'
    $playlist = Join-Path $run.Path '播放列表.mp4'
    [IO.File]::WriteAllLines($playlist,[string[]]@('#EXTM3U','https://example.invalid/remote.ts'))
    $invalid = Start-NoticeProcess $playlist
    if (!$invalid.WaitForExit(12000) -or $invalid.ExitCode -ne 0) { throw 'Invalid file relaunch did not redirect.' }
    Wait-NoticeEvent $declined 'Offline playback rejected InvalidDataException'
    if ((Read-NoticeLog) -match 'Offline playback advancing') { throw 'A renamed playlist started playback.' }
    $redirect = Start-NoticeProcess $sample
    if (!$redirect.WaitForExit(12000) -or $redirect.ExitCode -ne 0) { throw 'Offline relaunch did not redirect.' }
    Wait-NoticeEvent $declined $playback
    Close-NoticeProcess $declined
    Assert-OfflineStartup
    Write-Output 'PASS Interrupted reading resumes independently. Declining enables local playback through the existing instance.'

    $offline = Start-NoticeProcess $sample
    Wait-NoticeEvent $offline 'Offline window ready' 2
    Wait-NoticeEvent $offline $playback 2
    Assert-OfflineStartup
    if ((Get-FileHash -LiteralPath $record).Hash -cne $declinedHash) { throw 'A restart rewrote the refusal.' }
    $database = Join-Path $profile 'tv.db'
    New-NoticeLibrary $database $sample
    $databaseHash = (Get-FileHash -LiteralPath $database).Hash
    & $ui -Process $offline -Profile $profile -Decision PlayDownload
    Wait-NoticeEvent $offline $playback 3
    if ((Get-FileHash -LiteralPath $database).Hash -cne $databaseHash -or
        (Read-NoticeLog) -match 'Application launch|Window activated|NavigateCore' -or
        (Test-Path -LiteralPath (Join-Path $profile 'cache'))) {
        throw 'Playing the download changed the library or started full services.'
    }
    Write-Output 'PASS Offline library filters remote paths, deduplicates local records and plays without changing the database.'
    & $ui -Process $offline -Profile $profile -Decision RestorePending
    if ((Get-FileHash -LiteralPath $record).Hash -cne $declinedHash) { throw 'A partial settings review changed the decision.' }
    Close-NoticeProcess $offline -Interrupt
    Assert-OfflineStartup -ExpectedLibraryHash $databaseHash
    $offline = Start-NoticeProcess
    Wait-NoticeEvent $offline 'Offline window ready' 3
    if ((Get-FileHash -LiteralPath $record).Hash -cne $declinedHash) { throw 'Closing the review changed the decision.' }
    Assert-OfflineStartup -ExpectedLibraryHash $databaseHash
    Assert-OfflineWorkers
    Write-Output 'PASS Interrupting the settings review retains the previous refusal, including in background workers.'
    & $ui -Process $offline -Profile $profile -Decision Restore
    Wait-NoticeEvent $offline 'Window activated'
    Wait-NoticeEvent $offline 'NavigateCore tag=vod prev='
    if ([IO.File]::ReadAllText($marker) -cne 'preserve') { throw 'The profile changed during consent.' }
    $approvedHash = (Get-FileHash -LiteralPath $record).Hash
    if ($approvedHash -ceq $declinedHash) { throw 'The explicit choice did not persist.' }
    Close-NoticeProcess $offline -Interrupt

    $accepted = Start-NoticeProcess
    Wait-NoticeEvent $accepted 'Window activated' 2
    Wait-NoticeEvent $accepted 'NavigateCore tag=vod prev=' 2
    Close-NoticeProcess $accepted -Interrupt
    if ((Get-FileHash -LiteralPath $record).Hash -cne $approvedHash) { throw 'A restart rewrote the acceptance.' }
    if ([regex]::Matches((Read-NoticeLog),'阅读免责声明已完成').Count -ne 3 -or
        [regex]::Matches((Read-NoticeLog),'阅读用户协议已完成').Count -ne 1 -or
        [regex]::Matches((Read-NoticeLog),'用户选择不同意协议，保持离线').Count -ne 1) {
        throw 'A document was skipped or prompted twice.'
    }
    Write-Output 'PASS Offline restart skips prompts. Reading and agreeing in settings restores browsing, including on restart.'

    [IO.File]::WriteAllText($record,'corrupt-test-record')
    $damaged = Start-NoticeProcess
    & $ui -Process $damaged -Profile $profile -Decision WaitDisclaimer
    Close-NoticeProcess $damaged -Interrupt
    if ([regex]::Matches((Read-NoticeLog),'Application launch').Count -ne 2 -or
        (Test-Path -LiteralPath (Join-Path $profile 'last-error.log'))) {
        throw 'Corrupt records must return to reading without launching the online window.'
    }
    Write-Output 'PASS A damaged record fails closed.'
} finally {
    try {
        foreach ($instance in $created) {
            try { Close-NoticeProcess $instance -Interrupt }
            finally { $instance.Dispose() }
        }
    } finally { Close-CinemaTestRun -Run $run }
}

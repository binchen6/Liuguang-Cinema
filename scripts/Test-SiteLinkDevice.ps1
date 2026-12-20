#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-]{4,64}$')][string]$Serial,
    [Parameter(Mandatory)][ValidateSet('Usb','Radio','Recovery','Lan')][string]$Route,
    [string]$AppDirectory='src/TV/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64',
    [switch]$VerifyMedia
)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/Use-Workspace.ps1" -AndroidBuild
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1"
$pkg='cn.liuguang.cinema.transportqa.debug'
if ((adb -s $Serial get-state) -ne 'device' -or $Serial.StartsWith('emulator-') -or
    !((adb -s $Serial shell dumpsys package $pkg) -match 'DEBUGGABLE') -or
    !(adb -s $Serial shell pm list instrumentation | Select-String "$pkg.test/.+target=$pkg\)")) {
    throw 'Build and install the isolated transport QA pair on the physical phone.'
}
$useCable=$Route -in 'Usb','Recovery'
$useRadio=$Route -in 'Radio','Recovery'
$lan=$null
if ($Route -eq 'Lan') {
    $addresses=@(adb -s $Serial shell ip -4 -o addr show dev wlan0 | ForEach-Object {
        if ($_ -match ' inet (\d+\.\d+\.\d+\.\d+)/\d+ ') { $Matches[1] }
    })
    if ($LASTEXITCODE -or $addresses.Count -ne 1) { throw 'Connect the phone to the same private Wi-Fi network as the PC.' }
    $lan=$addresses[0]
}
if ($useCable) {
    $usb=@(adb devices -l | Where-Object { $_ -match '^\S+\s+device\b' -and $_ -notmatch '^emulator-|^[^ ]+:\d+\s' })
    if ($usb.Count -ne 1 -or $usb[0].Split([char[]]" ")[0].Trim() -cne $Serial) {
        throw 'A single matching USB target is required by the production cable service.'
    }
}
if ((adb -s $Serial reverse --list) -match '\btcp:41767\b') { throw 'Existing USB mapping will not be replaced.' }
if ($useRadio -and !((adb -s $Serial shell dumpsys package $pkg) -match 'android.permission.BLUETOOTH_CONNECT: granted=true')) {
    throw 'The isolated app needs nearby-device access and an existing bond.'
}
$root=(Resolve-Path "$PSScriptRoot/..").Path
$app=(Resolve-Path $AppDirectory).Path
$fixtureNames='TV_DATA_ROOT','CINEMA_LINK_TEST_DIR','CINEMA_LINK_DEVICE','CINEMA_LINK_PHYSICAL','CINEMA_LINK_RADIO','CINEMA_LINK_TEST_LAN','CINEMA_LINK_CABLE','CINEMA_LINK_TEST_MEDIA','CINEMA_LINK_TEST_PREFERENCES','CINEMA_LINK_TEST_PAGES','CINEMA_VERIFY_RFCOMM'
$original=@{}
foreach($name in $fixtureNames){$original[$name]=[Environment]::GetEnvironmentVariable($name)}
$work=New-CinemaTestRun -Purpose physical-link
$dir=$work.Path
$run=[IO.Path]::GetRelativePath($root,$dir)
$desktop=$null
$mobile=$null
$sent=$false
$success=$false
try {
    $env:TV_DATA_ROOT=Join-Path $dir 'data'
    $env:CINEMA_LINK_TEST_DIR=$dir
    $env:CINEMA_LINK_DEVICE='1'
    $env:CINEMA_LINK_PHYSICAL='1'
    $env:CINEMA_LINK_RADIO=switch($Route){Radio {'only'} Recovery {'fallback'} default {$null}}
    $env:CINEMA_LINK_TEST_LAN=$lan
    $env:CINEMA_LINK_CABLE=if($useCable){'usb'}else{$null}
    $env:CINEMA_LINK_TEST_MEDIA=if($VerifyMedia){'1'}else{$null}
    $env:CINEMA_LINK_TEST_PREFERENCES=$null
    $env:CINEMA_LINK_TEST_PAGES=$null
    $env:CINEMA_VERIFY_RFCOMM=$null
    $desktop=Start-Process -FilePath (Get-Command pwsh).Source -WindowStyle Hidden -PassThru -ArgumentList @(
        '-NoProfile','-File','scripts/run-release-regressions.ps1','-RepositoryAdaptationOnly','-OutputDirectory',$run,'-AppDirectory',('"'+$app+'"')
    ) -WorkingDirectory $root -RedirectStandardOutput "$dir/desktop.log" -RedirectStandardError "$dir/desktop.err"
    $invite=Join-Path $dir 'invite.tmp'
    $limit=[DateTime]::UtcNow.AddSeconds(90)
    while (![IO.File]::Exists($invite) -or (Get-Item -LiteralPath $invite).Length -lt 120) {
        if ($desktop.HasExited -or [DateTime]::UtcNow -gt $limit) { throw 'No physical invitation.' }
        Start-Sleep -Milliseconds 220
    }
    $ticket=[IO.File]::ReadAllText($invite).Trim()
    $localAddress=$ticket -cmatch '^liuguang://site/v1\?host=\d+\.\d+\.\d+\.\d+&'
    if (($lan -and !$localAddress) -or (!$lan -and !$ticket.StartsWith('liuguang://site/v1?host=&')) -or
        $ticket.Contains('&bt=1') -ne $useRadio -or
        $ticket.Contains('&cable=1') -ne $useCable) { throw 'Unexpected invitation route.' }
    adb -s $Serial shell "run-as $pkg sh -c 'mkdir -p files && test ! -e files/invite.tmp'"
    if ($LASTEXITCODE) { throw 'Guest already has a pending invitation.' }
    $sent=$true
    & "$PSScriptRoot/Write-AndroidGuestFile.ps1" -Serial $Serial -Package $pkg -Name invite.tmp -Bytes ([Text.Encoding]::UTF8.GetBytes($ticket))
    $opts=@('-s',$Serial,'shell','am','instrument','-w','-r','-e','windows','1','-e','physicalTransport','1')
    if ($useCable) { $opts+=@('-e','cable','1') }
    if ($useRadio) { $opts+=@('-e','physicalRadio','1') }
    if ($Route -eq 'Recovery') { $opts+=@('-e','fallback','1') }
    $opts+=@('-e','class','cn.liuguang.cinema.LinkedDeviceTest#windowsService',"$pkg.test/androidx.test.runner.AndroidJUnitRunner")
    $mobile=Start-Process -FilePath (Get-Command adb).Source -WindowStyle Hidden -PassThru -ArgumentList $opts -RedirectStandardOutput "$dir/android.log" -RedirectStandardError "$dir/android.err"
    $started=$false
    $limit=[DateTime]::UtcNow.AddSeconds(280)
    do {
        $finished=$mobile.WaitForExit(500)
        $messages=@(Get-Content -LiteralPath "$dir/android.log" -Encoding UTF8)
        if ($Route -eq 'Usb') {
            foreach ($state in 'pending','cleared') {
                if ($messages -ccontains "QA transport handoff=$state") {
                    $signal=Join-Path $dir "phone-entry-$state.tmp"
                    if (![IO.File]::Exists($signal)) { [IO.File]::WriteAllText($signal,'1') }
                }
            }
        }
        if ($messages -ccontains 'QA transport checkpoints=verified') {
            $checkpoint = Join-Path $dir 'phone-verified.tmp'
            if (![IO.File]::Exists($checkpoint)) { [IO.File]::WriteAllText($checkpoint,'1') }
        }
        if (!$started -and !$finished -and ($messages -match '^QA foreground-request')) {
            adb -s $Serial shell am start -W -n "$pkg/cn.liuguang.cinema.MainActivity" | Out-Null
            if ($LASTEXITCODE) { throw 'QA activity could not be started.' }
            $started=$true
        }
        if ($desktop.HasExited -and $desktop.ExitCode) { throw 'Windows did not complete the transport assertions.' }
        if ([DateTime]::UtcNow -gt $limit) { throw 'Physical link test timed out.' }
    } while(!$finished)
    if ($mobile.ExitCode -or !($messages -match '^OK \(1 test\)') -or !($messages -match '^INSTRUMENTATION_CODE: -1') -or
        !($messages -match '^QA transport sessions=\d+ wireless=\d+ synchronized=true$')) { throw 'Android transport or sync check failed.' }
    if ($Route -eq 'Usb' -and ($messages -cnotcontains 'QA transport handoff=pending' -or
        $messages -cnotcontains 'QA transport handoff=cleared')) { throw 'Physical USB handoff did not finish.' }
    if (!$desktop.WaitForExit(85000) -or $desktop.ExitCode -or
        !(Select-String -Path "$dir/desktop.log" -SimpleMatch 'Reconnected phone preserves the component setting' -Quiet)) {
        throw 'Windows did not finish the second session.'
    }
    if ((adb -s $Serial reverse --list) -match '\btcp:41767\b') { throw 'USB mapping was not released.' }
    $success=$true
} finally {
    try {
        if ($mobile -and !$mobile.HasExited) {
            adb -s $Serial shell am force-stop $pkg
            if (!$mobile.WaitForExit(5000)) { $mobile.Kill() }
        }
        if ($desktop -and !$desktop.HasExited) {
            [IO.File]::WriteAllText((Join-Path $dir 'phone-aborted.tmp'),'1')
            if (!$desktop.WaitForExit(15000)) { $desktop.Kill($true);$desktop.WaitForExit() }
        }
        if ($sent) { adb -s $Serial shell "run-as $pkg rm -f files/invite.tmp" }
        if ($mobile -and !$success) {
            $cleanup = adb -s $Serial shell am instrument -w -r -e physicalTransport 1 -e class 'cn.liuguang.cinema.LinkedDeviceTest#interruptedTransportCleanup' "$pkg.test/androidx.test.runner.AndroidJUnitRunner"
            if ($LASTEXITCODE -or !($cleanup -match '^OK \(1 test\)') -or $cleanup -match '^INSTRUMENTATION_STATUS_CODE: -[1234]') {
                Write-Warning 'Check interrupted guest cleanup before another run.'
            } else { 'QA transport interrupted fixture released' }
        }
        if (Test-Path -LiteralPath "$dir/android.log") {
            Get-Content "$dir/android.log" | ForEach-Object {
                if ($_ -match '^QA (?:foreground[-a-z]+|transport [A-Za-z0-9= ]+)$|^OK \(1 test\)|^Tests run:|^INSTRUMENTATION_CODE:') { $_ }
                elseif ($_ -match '\b(?:LinkedDeviceTest|LinkService|LinkProtocol|DirectoryHost)\.kt:\d+') { $Matches[0] }
                elseif ($_ -match '^INSTRUMENTATION_STATUS: stack=([\w.]+)') { $Matches[1] }
            } | Select-Object -First 25
        }
        if (Test-Path -LiteralPath "$dir/desktop.log") {
            Get-Content "$dir/desktop.log" | Where-Object { $_ -match '^(?:Linked Android (media|end):|[0-9]+ repository adaptation checks passed|PASS (?:Physical|ADB USB|USB reconnect|Android (?:progress|and Windows|reconnects|home|detail|favorite)|Desktop pagination|Chinese query|Phone component|Real phone form|Authorized phone|Already committed|Windows resolves|Reconnected phone|C# resolves)|FAIL )' } | Select-Object -Last 28
        }
        if (!$success -and (Test-Path -LiteralPath "$dir/desktop.err")) {
            Get-Content "$dir/desktop.err" | ForEach-Object {
                if ($_ -match '\b[\w.]+Exception\b|site-link-regressions.cs:.*?(\d+)|error CS\d+') { $Matches[0] }
                if ($_ -match '手机暂时无法读取|该站点需要扫码|手机解析结果需要|手机访问站点|手机未授予|手机读取超时|站点或分集已过期|原分集已变化|手机已重新连接|分集已失效|待复核') { $Matches[0] }
            } | Select-Object -First 9
        }
    } finally {
        if ($desktop) { $desktop.Dispose() }
        if ($mobile) { $mobile.Dispose() }
        foreach($name in $fixtureNames){[Environment]::SetEnvironmentVariable($name,$original[$name])}
        Close-CinemaTestRun -Run $work
    }
}
"PASS Physical $Route Android to Windows"

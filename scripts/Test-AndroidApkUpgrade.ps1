#requires -Version 7.4
# Rehearse a signed upgrade entirely inside a temporary, empty emulator overlay.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Apk,
    [Parameter(Mandatory)][ValidateSet('phone','tv')][string]$Profile,
    [string]$UpgradeFrom = (Join-Path $PSScriptRoot '../artifacts/installers/Android-3.0.6/Liuguang-Cinema-Android-3.0.6.apk'),
    [ValidatePattern('^v[0-9]+\.[0-9]+\.[0-9]+$')][string]$Tag = 'v3.2.0'
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Use-Workspace.ps1" -AndroidBuild
$oldApk = (Resolve-Path -LiteralPath $UpgradeFrom).Path
$newApk = (Resolve-Path -LiteralPath $Apk).Path
$baselines = @{
    'e49b2dbcc46af8268a72bf45dceebf8c29d07cab5cbccb600240fd090d87128e' = 30006
    'f9e80ce513c4f0e6539d2f27a8e02f38c368ff855a1bdc81ef84d6b62c7a0781' = 30003
}
$previousCode = $baselines[(Get-FileHash -Algorithm SHA256 -LiteralPath $oldApk).Hash]
if (!$previousCode) { throw 'Expected an original signed 3.0.6 or 3.0.3 APK.' }
$signer = 'ec4cfb37ef3e86e0470b4790c6e044832dd37929c41bf2c9a5d625aa7695e429'
& "$PSScriptRoot/../Android/scripts/Test-ReleaseApk.ps1" -Tag $Tag -Signed -UpgradeFrom $oldApk -Apk $newApk -ExpectedCertificate $signer
$expected = [version]$Tag.TrimStart('v')
$code = 10000*$expected.Major + 100*$expected.Minor + $expected.Build
& "$PSScriptRoot/Invoke-AndroidTest.ps1" -Profile $Profile -Gpu host -Fixtures catalog,media -Test {
    param($serial,$scratch)
    $package='cn.liuguang.cinema'
    if ($serial -notmatch '^emulator-55(80|86)$' -or (& $adb -s $serial shell getprop ro.kernel.qemu) -ne '1') { throw 'Disposable emulator required' }
    if ((& $adb -s $serial shell pm path $package 2>$null) -match '^package:') { throw 'Not an empty device image' }
    function Invoke-UpgradeDevice {
      $out=& $adb -s $serial @args
      if ($LASTEXITCODE) { throw "adb command failed $LASTEXITCODE" }
      $out
    }
    function Get-UpgradeNodes {
      for ($i=0; $i -lt 4; $i++) {
        $content = (Invoke-UpgradeDevice exec-out uiautomator dump /dev/tty) -join ' '
        if ($content -match '(?s)(<hierarchy\b.*</hierarchy>)') {
            $tree=[xml]$Matches[1]
            # AOSP's first immersive screen has a system-owned one-time tutorial.
            # Match both tutorial strings and its exact owner. Do not accept permission prompts.
            $system=$tree.SelectNodes("//node[@package='com.android.systemui' or @package='android']")
            $tutorial=$system | Where-Object { $_.text -match '^(Viewing full screen|正在全屏观看|正在全屏显示|以全屏模式观看|以全屏模式显示|正在使用全屏模式)$' } | Select-Object -First 1
            if ($tutorial) {
                $accept=$system | Where-Object { $_.package -eq $tutorial.package -and $_.clickable -eq 'true' -and
                    $_.enabled -eq 'true' -and $_.text -match '^(Got it|知道了|我知道了|明白了)$' } | Select-Object -First 1
                if ($null -ne $accept -and $accept.bounds -match '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$'){
                    $x=[int](([int]$Matches[1]+[int]$Matches[3])/2)
                    $y=[int](([int]$Matches[2]+[int]$Matches[4])/2)
                    $null=Invoke-UpgradeDevice shell input tap $x $y
                    Start-Sleep -Milliseconds 650
                    continue
                }
            }
            $nodes=@($tree.SelectNodes("//node[@package='$package']"))
            if ($nodes.Count) {return $nodes}
        }
        Start-Sleep -Milliseconds 300
      }
      throw 'No application window available'
    }
    function Start-UpgradeApp([switch]$Reading) {
      $null=Invoke-UpgradeDevice shell am start -W -n "$package/.MainActivity" -a android.intent.action.MAIN -c android.intent.category.LAUNCHER
      if (!$Reading) { Start-Sleep -Milliseconds 1300 }
    }
    function Import-UpgradeFixture {
      $null=Invoke-UpgradeDevice shell am start -W -n "$package/.MainActivity" -a android.intent.action.SEND -t text/plain --es android.intent.extra.TEXT 'http://10.0.2.2:41792/box.json'
      Start-Sleep -Milliseconds 500
    }

    function Find-UpgradeControl([string]$Pattern,[int]$Scrolls=0) {
      for($i=0;$i -le $Scrolls;$i++){
        $nodes=@(Get-UpgradeNodes)
        if ($VerbosePreference -eq 'Continue') {
            # Only report navigation controls on the disposable, empty fixture.
            $labels=@($nodes | ForEach-Object { $_.text; $_.'content-desc' } | Where-Object {
                $_ -cmatch '^(?:[\p{IsCJKUnifiedIdeographs}0-9 ·：/]{1,16}|[0-9: ]{4,10})$'
            } | Select-Object -Unique -First 38)
            Write-Verbose "Upgrade screen $Profile $i : $($labels -join ',')"
        }
        $chosen=$nodes|Where-Object {($_.text -match $Pattern -or $_.'content-desc' -match $Pattern) -and $_.bounds -match '^\[\d+,\d+\]\[\d+,\d+\]$'} |Select-Object -First 1
        if ($chosen) { return $chosen }
        if ($i -lt $Scrolls) {
            $screen = (& $adb -s $serial shell wm size) -join ' '
            if ($screen -notmatch '(\d+)x(\d+)(?!.*\d+x\d+)'){throw 'Missing resolution'}
            $x=[int]([int]$Matches[1]*0.53)
            $bottom=[int]([int]$Matches[2]*0.77)
            $top=[int]([int]$Matches[2]*0.31)
            $null=Invoke-UpgradeDevice shell input swipe $x $bottom $x $top 440
            Start-Sleep -Milliseconds 400
        }
      }
      throw "Expected $Pattern"
    }
    function Wait-UpgradeControl([string]$Pattern,[int]$Seconds=12) {
      $watch = [Diagnostics.Stopwatch]::StartNew()
      while ($watch.Elapsed.TotalSeconds -lt $Seconds) {
        $nodes = @(Get-UpgradeNodes)
        $chosen = $nodes | Where-Object { ($_.text -match $Pattern -or $_.'content-desc' -match $Pattern) -and $_.bounds -match '^\[\d+,\d+\]\[\d+,\d+\]$' } | Select-Object -First 1
        if ($chosen) { return $chosen }
        Start-Sleep -Milliseconds 400
      }
      throw "Expected $Pattern (after ${Seconds}s)"
    }
    function Invoke-UpgradeTap($Target,[string]$Pattern,[switch]$Immediate){
      if ($target.package -ne $package -or $target.enabled -ne 'true') { throw "Inactive target $Pattern" }
      if ($target.bounds -notmatch '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') { throw "No bounds for $Pattern" }
      if ([int]$Matches[3] -le [int]$Matches[1] -or [int]$Matches[4] -le [int]$Matches[2]) { throw "Empty bounds for $Pattern" }
      $x=[int](([int]$Matches[1]+[int]$Matches[3])/2)
      $y=[int](([int]$Matches[2]+[int]$Matches[4])/2)
      $null=Invoke-UpgradeDevice shell input tap $x $y
      if (!$Immediate) { Start-Sleep -Milliseconds 920 }
    }
    function Select-UpgradeControl([string]$Pattern,[int]$Scrolls=0){
      Invoke-UpgradeTap (Find-UpgradeControl $Pattern $Scrolls) $Pattern
    }
    function Get-ReadingButton($Nodes,[string]$Pattern) {
        # Compose may put the disabled state on the button and the name on its child.
        $items=@($Nodes | Where-Object { $_.text -match $Pattern -or $_.'content-desc' -match $Pattern })
        if (!$items.Count) { return }
        $owners=@(foreach ($item in $items) {
            $owner=$item.SelectSingleNode("ancestor-or-self::node[@package='$package' and (@class='android.widget.Button' or @clickable='true' or @enabled='false')][1]")
            if ($null -eq $owner) { throw "No reading control for $Pattern" }
            $owner
        })
        if (@($owners.bounds | Sort-Object -Unique).Count -ne 1) { throw "Ambiguous reading control for $Pattern" }
        $owners[0]
    }
    function Confirm-UpgradeReading([Diagnostics.Stopwatch]$Clock) {
        # The clock starts before the launch or the gesture opening that document.
        # Require actual disabled and enabled UI states. Never infer consent from time alone.
        foreach ($step in 'notice','decline','agree') {
            $notice=$step -eq 'notice'
            $title=if ($notice) { '^(免责声明|Disclaimer)$' } else { '^(用户协议|User Agreement)$' }
            $number=if ($notice) { '^1\s*/\s*2$' } else { '^2\s*/\s*2$' }
            $label=if ($notice) { '(?:已阅|I have read)' } else { '(?:同意|Agree)' }
            $observed=$false
            $pressed=$false
            while ($Clock.ElapsedMilliseconds -lt 30000) {
                $nodes=@(Get-UpgradeNodes)
                if (($nodes.text -match $title) -and ($nodes.text -match $number)) {
                    $pending=Get-ReadingButton $nodes ("^$label\s*[(（][1-5][)）]$")
                    $ready=Get-ReadingButton $nodes ("^$label$")
                    if ($pending) {
                        if ($pending.enabled -ne 'false' -or $ready) { throw "Invalid disabled state for $step" }
                        $observed=$true
                        if ($step -eq 'decline') {
                            $decline=Get-ReadingButton $nodes '^(不同意|Disagree|Decline)$'
                            if (!$decline -or $decline.enabled -ne 'true') { throw 'Decline must be available during countdown' }
                            Invoke-UpgradeTap $decline 'decline'
                            $pressed=$true
                            break
                        }
                    } elseif ($ready) {
                        if (!$observed -or $step -eq 'decline') { throw "Missing visible disabled countdown for $step" }
                        if ($ready.enabled -ne 'true' -or $Clock.ElapsedMilliseconds -lt 5000) { throw "Premature confirmation for $step" }
                        "PASS $step disabled then enabled, transitionMs=$($Clock.ElapsedMilliseconds)"
                        $Clock.Restart()
                        Invoke-UpgradeTap $ready $step -Immediate
                        $pressed=$true
                        break
                    }
                }
                Start-Sleep -Milliseconds 100
            }
            if (!$pressed) { throw "Missing upgrade reading step $step" }
            if ($step -eq 'decline') {
                $null=Find-UpgradeControl '^(离线模式|Offline mode)$'
                $null=Find-UpgradeControl '^(打开本地文件|Open local file)$' 2
                Select-UpgradeControl '^(查看已下载媒体|View downloaded media)$' 3
                $null=Find-UpgradeControl '^(已下载媒体|Downloaded media)$'
                Select-UpgradeControl '^(返回离线首页|Back to offline home)$'
                $null=Invoke-UpgradeDevice shell am force-stop $package
                Start-UpgradeApp
                $null=Find-UpgradeControl '^(离线模式|Offline mode)$'
                $again=Find-UpgradeControl '^(重新阅读用户协议|Read user agreement again)$' 4
                'PASS immediate decline, offline actions and offline restart'
                $Clock.Restart()
                Invoke-UpgradeTap $again 'read agreement again' -Immediate
            }
        }
    }
    function Open-UpgradeSettings {
      $null=Invoke-UpgradeDevice shell am force-stop $package
      Start-UpgradeApp
      Select-UpgradeControl '^我的$'
      Select-UpgradeControl '^外观与偏好$' 4
    }

    function Start-UpgradeEpisode {
        # A default first episode after a lost selection is not a successful migration.
        $null=Find-UpgradeControl '^蓝光原画$' 3
        Select-UpgradeControl '^第2集$' 3
        Start-Sleep -Seconds 14
        $null=Invoke-UpgradeDevice shell input keyevent BACK
        Start-Sleep -Milliseconds 900
    }
    function Get-UpgradeResume {
        $caption = if ($Profile -eq 'tv') { '^续看\s+(\d{2}:\d{2})$' } else { '^看到\s+(\d{2}:\d{2})$' }
        $time=Find-UpgradeControl $caption 2
        if ($time.text -notmatch $caption -and $time.'content-desc' -notmatch $caption) { throw 'Missing resume time' }
        $mark=$Matches[1]
        if ($mark -eq '00:00') { throw 'Playback did not advance' }
        $episode=Find-UpgradeControl '^第2集$' 3
        # Compose maps SemanticsProperties.Selected to @selected='true' only for Role.Tab,
        # and to @checked='true' for Role.Button (used by phone and TV episode chips).
        if (!$episode.SelectSingleNode("ancestor-or-self::node[@package='$package' and (@selected='true' or @checked='true')]") -and
            !$episode.SelectSingleNode("descendant::node[@package='$package' and (@selected='true' or @checked='true')]")) {
            throw 'The selected episode is not the second episode'
        }
        $first = $episode.OwnerDocument.SelectNodes("//node[@package='$package']") |
            Where-Object { ($_.text -match '^第1集$' -or $_.'content-desc' -match '^第1集$') -and $_.bounds -match '^\[\d+,\d+\]\[\d+,\d+\]$' } |
            Select-Object -First 1
        if ($first -and (
            $first.SelectSingleNode("ancestor-or-self::node[@package='$package' and (@selected='true' or @checked='true')]") -or
            $first.SelectSingleNode("descendant::node[@package='$package' and (@selected='true' or @checked='true')]")
        )) {
            throw 'The first episode should not be selected'
        }
        $mark
    }
    function Get-UpgradeIdentity {
      $details = (Invoke-UpgradeDevice shell dumpsys package $package) -join "`n"
      if($details -notmatch '(?m)^\s*(?:userId|appId)=(\d+)'){throw 'Missing uid'}
      $uid=$matches[1]
      if ($details -notmatch '(?m)^\s*firstInstallTime=(\d+-\d+-\d+ \d+:\d+:\d+)'){throw 'Missing install time'}
      $installed=$matches[1]
      if ($details -notmatch 'versionCode=(\d+)'){ throw 'Missing version' }
      [pscustomobject]@{ uid=$uid; installed=$installed; version=$Matches[1] }
    }

    if ((Invoke-UpgradeDevice install $oldApk) -notcontains 'Success') { throw 'Baseline install failed' }
    Start-UpgradeApp

    Import-UpgradeFixture

    Select-UpgradeControl '^导入$'
    $null=Wait-UpgradeControl '^已导入 · 1$' 15
    Start-Sleep -Milliseconds 500

    $null=Invoke-UpgradeDevice shell input keyevent BACK
    Start-Sleep -Milliseconds 750

    if ($Profile -eq 'tv') {
        Open-UpgradeSettings

        Select-UpgradeControl '^布局与动效$'
        Select-UpgradeControl '^大屏电视$' 5
        $null=Find-UpgradeControl '^遥控器焦点、横向片单和全屏播控'
        Start-Sleep -Milliseconds 500

        $null=Invoke-UpgradeDevice shell am force-stop $package
        Start-UpgradeApp

        $null=Wait-UpgradeControl '^精选推荐$' 12
        Select-UpgradeControl '^详情$'
        Select-UpgradeControl '^收藏$'
        $null=Find-UpgradeControl '^已收藏$'
        Start-UpgradeEpisode
        Start-Sleep -Milliseconds 1200
        $null=Invoke-UpgradeDevice shell am force-stop $package
        Start-UpgradeApp
        $null=Wait-UpgradeControl '^精选推荐$' 12
        Select-UpgradeControl '^详情$'
        $null=Find-UpgradeControl '^已收藏$'
        $resumeBefore=Get-UpgradeResume
        "PASS baseline episode 2 at $resumeBefore"
    } else {
        Select-UpgradeControl '^收藏$'
        $null=Find-UpgradeControl '^取消收藏$'
        Select-UpgradeControl '^海的尽头是灯塔$'
        Start-UpgradeEpisode
        Start-Sleep -Milliseconds 1200
        $null=Invoke-UpgradeDevice shell am force-stop $package
        Start-UpgradeApp
        Invoke-UpgradeTap (Wait-UpgradeControl '^海的尽头是灯塔$' 12) '^海的尽头是灯塔$'
        $resumeBefore=Get-UpgradeResume
        "PASS baseline episode 2 at $resumeBefore"
        $null=Find-UpgradeControl '^继续观看|^续看'
        Open-UpgradeSettings
        Select-UpgradeControl '^跟随系统$' 2
        Select-UpgradeControl '^经典深色$' 3
    }

    $before=Get-UpgradeIdentity
    if ([int]$before.version -ne $previousCode){throw 'Unexpected baseline version'}
    $null=Invoke-UpgradeDevice shell am force-stop $package
    $res=Invoke-UpgradeDevice install -r $newApk
    if ($res -notcontains 'Success'){throw 'Upgrade install failed'}
    $after=Get-UpgradeIdentity
    if ([int]$after.version -ne $code -or $after.uid -ne $before.uid -or $after.installed -ne $before.installed){throw 'Upgrade identity mismatch'}
    "PASS $previousCode=>$code, identical UID and firstInstallTime"
    $readingClock=[Diagnostics.Stopwatch]::StartNew()
    Start-UpgradeApp -Reading:($code -gt 30006)
    if ($code -gt 30006) { Confirm-UpgradeReading $readingClock }
    Start-Sleep -Milliseconds 1400

    if ($Profile -eq 'tv') {
        $null=Wait-UpgradeControl '^精选推荐$' 12
        Select-UpgradeControl '^详情$'

        $null=Find-UpgradeControl '^已收藏$'
        $resumeAfter=Get-UpgradeResume
        if ($resumeBefore -cne $resumeAfter) { throw "TV resume time changed during upgrade ($resumeBefore => $resumeAfter)" }
        "PASS TV episode 2 at $resumeAfter"
        "PASS TV repository, layout, favorite, resume"
        $null=Invoke-UpgradeDevice shell input keyevent BACK
        Start-Sleep -Milliseconds 800
        Select-UpgradeControl '^搜索$'

        $null=Find-UpgradeControl '^ABC$'
        $null=Find-UpgradeControl '^WXYZ$'
        "PASS TV keyboard after upgrade"
    } else {
        Select-UpgradeControl '^我的$'

        $null=Find-UpgradeControl '^看过\s*1\s*部.*收藏\s*1\s*部'
        $null=Find-UpgradeControl '^经典深色$' 2
        $null=Find-UpgradeControl '^1 个仓库.*6 个站点' 2
        "PASS Phone repository, theme, favorite and history"
        Select-UpgradeControl '^观看记录$'

        $null=Find-UpgradeControl '^海的尽头是灯塔$'
        $null=Find-UpgradeControl '第2集.*星海片库'
        $null=Find-UpgradeControl ('^(?:看到\s+)?'+[regex]::Escape($resumeBefore)+'(?:\s+/\s+\d{2}:\d{2})?$')
        "PASS Phone history card after upgrade, episode 2 at $resumeBefore"
    }
}

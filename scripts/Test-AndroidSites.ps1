#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_-]{4,64}$')][string]$Serial,
    [Parameter(Mandatory)][string]$Sources,
    [ValidateRange(1,12)][int[]]$Repository,
    [ValidateRange(1,4096)][int]$Limit=4096,
    [ValidateRange(0,65535)][int]$Start=0,
    [ValidateRange(1,5)][int]$Parallel=3,
    [ValidateRange(1150,120000)][int]$SampleMs=1300,
    [ValidateRange(0,65535)][int[]]$Positions,
    [ValidateRange(0,63)][int]$Item=0,
    [ValidateRange(-1,255)][int]$Line=-1,
    [switch]$InspectOnly,
    [switch]$ReviewScripts,
    [switch]$PlayerShape,
    [ValidateSet('system','ali','dnspod')][string]$ReviewDns='system',
    [ValidateCount(1,96)][ValidatePattern('^[0-9a-f]{64}$')][string[]]$ScriptPins,
    [switch]$Decode,
    [switch]$Recover,
    [ValidatePattern('^[a-z0-9-]{1,36}$')][string]$Batch=('inventory-'+[guid]::NewGuid().ToString('N').Substring(0,12))
)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/Use-Workspace.ps1" -AndroidBuild
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1"
$guest='cn.liuguang.cinema.sitelinkqa.debug'
$runner="$guest.test/androidx.test.runner.AndroidJUnitRunner"
$OutputEncoding=[Text.UTF8Encoding]::new($false)
$roots=@(Get-Content -LiteralPath $Sources -Encoding UTF8 | Where-Object { $_.Trim() } | ForEach-Object {
    if ($_ -notmatch '(https?://\S+)\s*$' -or [regex]::Matches($_,'https?://').Count -ne 1) { throw 'Exactly one source URL per line required.' }
    $url=$Matches[1]
    if (![Uri]::IsWellFormedUriString($url,[UriKind]::Absolute) -or ([Uri]$url).UserInfo) { throw 'Invalid URL or inline credentials.' }
    $url
})
if ($roots.Count -notin 1..12 -or @($roots | Sort-Object -Unique).Count -ne $roots.Count) { throw 'Expected 1–12 distinct authorized sources.' }
if ($ReviewDns -ne 'system' -and !($ReviewScripts -or $ScriptPins)) { throw 'DNS comparison is limited to script review on the test AVD.' }
if ($ReviewScripts -or $ScriptPins) {
    if ($InspectOnly -or $Repository.Count -ne 1 -or ($ReviewScripts -and ($ScriptPins -or $Decode -or $Recover)) -or
        $Serial -cnotmatch '^emulator-55(80|82|84|86)$' -or (adb -s $Serial shell getprop ro.kernel.qemu) -cne '1') {
        throw 'Inspect or run a pinned script batch on one input in the disposable site-link AVD only.'
    }
    if ($ScriptPins -and (@($ScriptPins | Where-Object {$_ -cnotmatch '^[0-9a-f]{64}$'}).Count -or
        @($ScriptPins | Sort-Object -Unique).Count -ne $ScriptPins.Count)) { throw 'Expected unique lowercase review receipts.' }
}
if (!$Repository) { $Repository=1..$roots.Count }
if (@($Repository | Where-Object {$_ -gt $roots.Count}).Count) { throw 'No such input.' }
if ((adb -s $Serial get-state) -ne 'device' -or !$((adb -s $Serial shell dumpsys package $guest) -match 'DEBUGGABLE') -or
   !((adb -s $Serial shell pm list instrumentation) -like "*$runner*target=$guest)*")) { throw 'Dedicated site-link debug and test APKs required.' }
$target=Join-Path (Split-Path -Parent $PSScriptRoot) "artifacts/site-results/$Batch"
if (Test-Path -LiteralPath $target) { throw 'Choose an unused batch name.' }
$null=New-Item -ItemType Directory -Path $target
# Persist only numeric positions, counts and closed status categories. A crash may
# include arbitrary component text and is never copied to the measurement table.
function ConvertTo-CinemaObservation([string]$Text) {
    if ($Text -cmatch '^QA (input=\d+ groups=\d+ unread=\d+ live=\d+ uz=\d+)$') { return $Matches[1] }
    if ($Text -cmatch '^QA (input=\d+ manifest=[a-f0-9]{16} sites=\d+)$') { return $Matches[1] }
    if ($Text -match '^QA (repos=\d+ failed=\d+ (?:sites|raw)=\d+|input=\d+ all=\d+ direct=\d+ csp=\d+/\d+ scripts=\d+|unique=\d+, authorized=\d+)') { return $Matches[1] }
    if ($Text -notmatch '^QA input=(\d+) position=(\d+) (.+)$') { return }
    $id="input=$($Matches[1]) position=$($Matches[2])"
    $data=$Matches[3]
    # Dedicated metadata has already been routed to its own file. Never
    # salvage action fields from a malformed or combined diagnostic line.
    if ($data -match '(?:^| )(?:runtime|settings|detailShape|playerShape|receipt|inspection)=') { return }
    if ($data -cmatch '^line=\d+ p=') {
        if ($PlayerShape -and $data -cmatch '^line=\d{1,4} p=(?:true|false) jx=(?:true|false) targets=\d{1,5} kind=(?:own|proxy|media|external|private|unsupported|none) empty=(?:true|false) denied=(?:true|false) rules=\d{1,5}$') { return "$id $data" }
        return
    }
    $parts=@([regex]::Matches($data,'(?:^| )((?:home|homeMs|classes|refreshed|category|opening|filter|changed|actions|folders|search|detail|lines|episodes|line|resolved|cloud|qualities|totalMs|scoped|media|frames|audio|pos|stalls|dropped|failedHttp|interaction|live|retryFrom|to|depth|entries|cards|enabled)=(?:-?\d+|true|false|none)|(?:route|tool|phase|decode|error)=[a-zA-Z0-9_-]{1,64}|timeout|catalog-only)(?= |$)') | ForEach-Object { $_.Groups[1].Value })
    if ($data -cmatch '(?:^| )document=(none|PAGE|DATA|LOGIN|RIGHTS|EXPIRED) followed=(true|false)(?= |$)') {
        $parts+="document=$($Matches[1])"
        $parts+="followed=$($Matches[2])"
    }
    if ($data -cmatch '(?:^| )skip=(metered|foreground)(?= |$)') { $parts+="skip=$($Matches[1])" }
    if ($data -ceq 'review=script') { $parts+='review=script' }
    if ($data.StartsWith('menu=')) { $parts+="menu="+($data.Substring(5).Split(',', [StringSplitOptions]::RemoveEmptyEntries).Length) }
    if ($data -cmatch '^(?:phase=(?:search|play) )?gap=(missing-search|empty-search|missing-player|empty-player|guarded-player)( directId=true)?$') {
        $parts+="gap=$($Matches[1])"
        if ($Matches[2]) { $parts+='directId=true' }
    }
    if ($data -match 'reason=(.*)$') {
        $reason=$Matches[1]
        $cause=switch -Regex ($reason) {
            '^UZD (TYPE|REF|SYNTAX|RANGE|URI|JSON|UNDEF|NOTFN|MAP|GET|CHILD|PARENT|NEXT|TRIM|MATCH|SPLIT|REPLACE|FIND|TEXT|ATTR|NOHTML|ATTRMISS|ATTRINDEX|ATTRNODE|ATTRREAD|ATTRCALL|ATTRDATA|DATACHILD|HTML|REMOVE|CLONE|SELECT|URL|BUFFER|LIST|CLASS|METHOD|OPTIONS|DOM|MESSAGE|TOAST|ENV|SNIFF|SNIFFORIGIN|SNIFFOPTIONS|SNIFFMULTI|SNIFFHEADER|SNIFFUA|SNIFFSCRIPT|SNIFFPAGE|PAGE(?:SCOPE|ADDRESS|ORIGIN|FETCH|HTTP|REDIRECT|BODY|TYPE|LOGIN|RIGHTS|EXPIRED|FORM|FRAME|NOPLAYER|SCRIPT|PLAYERS|NOSOURCE|SOURCES|MEDIA)|AUDIO|MISSING|FORMAT|FILTER|PLAYER|UPSTREAM|UNKNOWN|BIND) H(0|[1-5][0-9]{2})(?: |$)' {
                "uz-$($Matches[1].ToUpperInvariant())-H$($Matches[2])"; break
            }
            '^DIRECTORY (PIPE_EMPTY|INIT_INTERRUPTED|PROCESS|PROVIDER_DEPENDENCY|ARCHIVE|NATIVE|NATIVE_ABI|NATIVE_CONFLICT|NATIVE_VERSION|NATIVE_MISSING|NATIVE_DEPENDENCY|NATIVE_JNI|NATIVE_NAMESPACE|NATIVE_FORMAT|STORAGE|PERMISSION|MISSING|DEPENDENCY|CONTRACT|INIT|PARAMETER|QUERY|STARTING|UPDATE|VERIFICATION)$' {
                'dir-' + $Matches[1].ToLowerInvariant().Replace('_','-'); break
            }
            '^DIRECTORY TRANSPORT$' {'scope-expired'; break}
            '^DIRECTORY NETWORK$' {'network'; break}
            '^DIRECTORY ' {'component'; break}
            '目录进程未返回内容|空管道 EOF' {'dir-pipe-empty'; break}
            'ABI|指令集|架构' {'abi'; break}
            '符号' {'symbol'; break}
            '依赖' {'dependency'; break}
            '原生库|JNI' {'native'; break}
            '未返回播放地址|没有返回.*地址|未能取得.*地址' {'no-address'; break}
            '超时' {'timeout'; break}
            '非公网|仅支持公网|禁止访问本机' {'nonpublic'; break}
            '取得.*公网地址|域名解析|备用解析' {'dns'; break}
            '来源或授权|报告请求失败|UZ 视频扩展报告错误' {'upstream'; break}
            '不支持|暂不' {'unsupported'; break}
            '扫码|登录|令牌|账号|授权|验证' {'auth'; break}
            '目录网络会话已结束，请重新发起请求' {'scope-expired'; break}
            '连接|网络|服务器|域名|请求失败|证书' {'network'; break}
            '目录组件|站点组件|组件加载' {'component'; break}
            '解析|格式|协议' {'format'; break}
            '空|未找到|无可用|没有' {'empty'; break}
            default {'other'}
        }
        $parts+="cause=$cause"
    }
    if ($parts.Count) { "$id $($parts -join ' ')" }
}
function Invoke-CinemaInventory([int]$Number) {
    $run=New-CinemaTestRun -Purpose site-probe
    $saved=$env:TV_DATA_ROOT
    $env:TV_DATA_ROOT=Join-Path $run.Path 'profile'
    $proc=$null
    $reader=$null
    $written=$false
    $log=Join-Path $run.Path 'device.log'
    $report=Join-Path $target "input-$Number.txt"
    try {
        adb -s $Serial shell "run-as $guest sh -c 'mkdir -p cache && test ! -e cache/qa-configs.txt'"
        if ($LASTEXITCODE) { throw 'Prior temporary input present. No files overwritten.' }
        $roots | adb -s $Serial shell -T "run-as $guest sh -c 'umask 077; set -C; cat > cache/qa-configs.txt'"
        if ($LASTEXITCODE) { throw 'Could not transfer inputs.' }
        $written=$true
        $opts=@('-s',$Serial,'shell','am','instrument','-w','-r','-e','physicalQa','1')
        if (!$Number) {
            $case='inspect'
            $opts+=@('-e','inspectSources','1')
        } else {
            $case='scenarios'
            if ($PlayerShape) { $opts+=@('-e','playerShape','1') }
            "sampleMs=$SampleMs item=$Item line=$Line recover=$($Recover.IsPresent.ToString().ToLowerInvariant()) decode=$($Decode.IsPresent.ToString().ToLowerInvariant())" | Add-Content -LiteralPath $report -Encoding UTF8
            $opts+=@('-e','scenarios','1','-e','repo',$Number,'-e','maxSites',$Limit,'-e','start',$Start,'-e','parallel',$Parallel,'-e','drill','1','-e','filterProbe','1','-e','item',$Item)
            if ($ReviewDns -ne 'system') { $opts+=@('-e','dns',$ReviewDns.ToLowerInvariant()) }
            if ($ReviewScripts) { $opts+=@('-e','scriptReview','inspect') }
            if ($ScriptPins) { $opts+=@('-e','scriptReview','verified','-e','scriptPins',($ScriptPins -join ',')) }
            if ($Positions) { $opts+=@('-e','positions',($Positions -join ',')) }
            if ($Line -ge 0) { $opts+=@('-e','line',$Line) }
            if ($Decode) { $opts+=@('-e','decode','1','-e','sampleMs',$SampleMs) }
            if ($Recover) { $opts+=@('-e','recover','1') }
        }
        $opts+=@('-e','class',"cn.liuguang.cinema.DirectoryInventoryDeviceTest#$case",$runner)
        $proc=Start-Process -FilePath (Get-Command adb).Source -WindowStyle Hidden -PassThru -ArgumentList $opts -RedirectStandardOutput $log -RedirectStandardError "$log.err"
        $launched=$false
        $deadline=[DateTime]::UtcNow.AddSeconds(60+$(if($Number){150+($SampleMs/1000+95)*$Limit}else{150*[Math]::Ceiling($roots.Count/3)}))
        # Read each probe record once, including a final unterminated line. Re-reading a
        # growing log for every poll made a multi-repository inventory quadratic.
        $reader=[IO.StreamReader]::new([IO.File]::Open($log,'Open','Read','ReadWrite'),[Text.Encoding]::UTF8)
        $partial=''
        $asked=$ready=$ok=$completed=$hasRepos=$failed=$false
        $locations=[Collections.Generic.HashSet[string]]::new()
        # Keep runtime metadata separate from action observations. A site
        # reaching scheduling alone cannot count as a completed attempt.
        $kinds=[Collections.Generic.Dictionary[int,string]]::new()
        $wakeCheck=[DateTime]::UtcNow.AddSeconds(60)
        do {
            $done=$proc.WaitForExit(2400)
            if ($done) { $proc.WaitForExit() }
            if ([DateTime]::UtcNow -gt $deadline) { throw 'Site instrumentation timed out.' }
            $lines=($partial+$reader.ReadToEnd()) -split '\r?\n'
            $end=$lines.Count
            if (!$done) { $end--; $partial=$lines[$end] }
            $clean=@(for($i=0; $i -lt $end; $i++) {
                $row=$lines[$i]
                switch -Regex ($row) {
                    '^QA foreground-request' { $asked=$true }
                    '^QA foreground-ready' { $ready=$true }
                    '^QA repos=' { $hasRepos=$true }
                    '^OK \(1 test\)' { $ok=$true }
                    '^INSTRUMENTATION_CODE: -1\s*$' { $completed=$true }
                    '^FAILURES|^INSTRUMENTATION_FAILED|^INSTRUMENTATION_STATUS_CODE: -[1234]' { $failed=$true }
                    'DirectoryInventoryDeviceTest\.kt:\d+' { if ($locations.Count -lt 2) { [void]$locations.Add($Matches[0]) } }
                }
                if ($Number -and $row -cmatch '^QA input=(\d{1,2}) position=(\d{1,6}) runtime=(uz|script|component|protocol) settings=(true|false)$') {
                    if ([int]$Matches[1] -ne $Number -or !$kinds.TryAdd([int]$Matches[2],$row.Substring(3))) {
                        throw 'Conflicting runtime position in this manifest.'
                    }
                    continue
                }
                if (($ReviewScripts -or $ScriptPins) -and $Number -and
                    $row -cmatch '^QA (input=\d{1,2} position=\d{1,6} (?:(?:detailShape|playerShape)=[01]{16}|receipt=[0-9a-f]{64} bytes=\d{1,7} methods=[01]{7} features=[01]{8}(?: shape=[01]{24})?|inspection=(?:dns|tls|connect|auth|removed|throttled|redirect|nonpublic|network|failed|timeout|protected|disabled|home|instance|section|interface|unsupported)))$') {
                    $Matches[1] | Add-Content -LiteralPath (Join-Path $target "review-$Number.txt") -Encoding UTF8
                    continue
                }
                if ($row.StartsWith('QA ')) { ConvertTo-CinemaObservation $row }
            })
            if (!$launched -and !$done -and $asked -and !$ready) {
                adb -s $Serial shell am start -W -n "$guest/cn.liuguang.cinema.MainActivity" | Out-Null
                $launched=$true
            }
            if ($ready -and !$done -and [DateTime]::UtcNow -ge $wakeCheck) {
                $wakeCheck=[DateTime]::UtcNow.AddSeconds(60)
                # A sleeping guest cannot provide real video frames. Never dismiss
                # another app's UI or change a system-wide screen timeout.
                if ((adb -s $Serial shell dumpsys power) -match '^\s*mWakefulness=(Dozing|Asleep)' -and
                    ((adb -s $Serial shell dumpsys window) -match 'mFocusedApp=.*cn\.liuguang\.cinema\.sitelinkqa\.debug/cn\.liuguang\.cinema\.MainActivity')) {
                    adb -s $Serial shell input keyevent KEYCODE_WAKEUP | Out-Null
                }
            }
            if ($clean.Count) { $clean | Add-Content -LiteralPath $report -Encoding UTF8 }
        } while(!$done)
        if ($proc.ExitCode -or !$ok -or !$completed -or $failed -or !$hasRepos) {
            $locations
            throw "Input $Number did not complete. Any saved observations are partial."
        }
        $observed=Get-Content -LiteralPath $report
        if ($kinds.Count) {
            $manifest=@($observed | Where-Object { $_ -cmatch '^input=\d+ manifest=[a-f0-9]{16} sites=\d+$' })
            if ($manifest.Count -ne 1 -or $manifest[0] -cnotmatch "^input=$Number manifest=[a-f0-9]{16} sites=(\d+)$" -or
                ($kinds.Keys | Measure-Object -Maximum).Maximum -ge [int]$Matches[1]) {
                throw 'Runtime positions must match the scenario manifest.'
            }
            $manifest + @($kinds.Keys | Sort-Object | ForEach-Object { $kinds[$_] }) |
                Set-Content -LiteralPath (Join-Path $target "runtime-$Number.txt") -Encoding UTF8
        }
        'instrumentation=complete' | Add-Content -LiteralPath $report
        if (!$Number){ $observed | Where-Object {$_ -notmatch 'manifest='} } else {
            $count=@($observed | ForEach-Object { if($_ -match '^input=\d+ position=\d+'){$Matches[0]} } | Sort-Object -Unique).Count
            "Input $Number observed=$count resolved=$(@($observed -match 'resolved=true cloud=false').Count) decodeAttempts=$(@($observed -match '^input=\d+ position=\d+ .*\bdecode=').Count) review=$(@($observed -match ' review=script').Count)"
        }
    } finally {
        try {
            if ($reader) { $reader.Dispose() }
            if ($proc) {
                if (!$proc.HasExited) { $proc.Kill(); adb -s $Serial shell am force-stop $guest | Out-Null }
                $proc.Dispose()
            }
            if ($written) {
                adb -s $Serial shell "run-as $guest rm -f cache/qa-configs.txt"
                if ($LASTEXITCODE){throw 'Could not verify guest input cleanup.'}
            }
        } finally {
            $env:TV_DATA_ROOT=$saved
            Close-CinemaTestRun -Run $run
        }
    }
}
"Batch $Batch"
Invoke-CinemaInventory 0
$failures=@()
if (!$InspectOnly) {
    foreach($number in $Repository) {
        try { Invoke-CinemaInventory $number }
        catch { $failures+=$number; Write-Warning "Input $number failed at line $($_.InvocationInfo.ScriptLineNumber)." }
    }
}
if ($failures.Count) { throw "Incomplete inputs: $($failures -join ',')" }

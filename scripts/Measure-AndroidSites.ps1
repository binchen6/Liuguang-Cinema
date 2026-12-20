#requires -Version 7.4
<#
.SYNOPSIS
Summarizes sanitized Test-AndroidSites reports offline. No adb, source list or account data.
.EXAMPLE
./scripts/Measure-AndroidSites.ps1 -Batch first
.EXAMPLE
./scripts/Measure-AndroidSites.ps1 -Batch first -Repository (1..7) -AsObject
.EXAMPLE
./scripts/Measure-AndroidSites.ps1 -Batch first,second -SampleMs 1300,8000 -AsObject
#>
[CmdletBinding(DefaultParameterSetName='Text')]
param(
    [Parameter(Mandatory,Position=0)][string[]]$Batch,
    [string]$ResultsRoot=(Join-Path $PSScriptRoot '../artifacts/site-results'),
    [ValidateRange(1150,120000)][int[]]$SampleMs=@(1300),
    [ValidateRange(1,128)][int]$Top=16,
    [ValidateCount(1,12)][ValidateRange(1,12)][int[]]$Repository,
    [switch]$Separate,
    [switch]$IncludePositions,
    [Parameter(ParameterSetName='Object')][Alias('PassThru')][switch]$AsObject,
    [Parameter(ParameterSetName='Json')][switch]$Json
)
Set-StrictMode -Version 3.0
$ErrorActionPreference='Stop'
$names=@($Batch | ForEach-Object { $_.Split(',',[StringSplitOptions]::TrimEntries) })
if (!$names.Count -or @($names | Where-Object { $_ -cnotmatch '^[a-z0-9-]{1,36}$' }).Count -or
    @($names | Sort-Object -Unique).Count -ne $names.Count) { throw '批次名只能用小写字母、数字和连字符，且不能重复。' }
if ($Repository -and @($Repository | Sort-Object -Unique).Count -ne $Repository.Count) {
    throw '指定的输入编号不能重复。'
}
if ($SampleMs.Count -ne 1 -and $SampleMs.Count -ne $names.Count) { throw 'SampleMs 传一个值或依次为每个批次指定一个值。' }
$stages=[ordered]@{
    Home='首页有分类或卡片'; Recommendations='首页有卡片'; Refresh='刷新有分类或卡片'
    Category='分类有条目'; Opening='补选分类有条目'; Filter='筛选有条目'; Folder='目录下钻有条目'
    Search='搜索有命中'; Detail='返回详情'; Lines='详情有线路'; Episodes='详情有分集'
    Resolve='取得非分享网址'; Decode='解码达标含纯音频'; Menu='菜单有条目'
}
$phaseMap=@{ home='Home'; refresh='Refresh'; category='Category'; opening='Opening'; filter='Filter'
    folder='Folder'; search='Search'; detail='Detail'; play='Resolve'; decode='Decode' }
$causes=@('abi','symbol','dependency','native','no-address','timeout','auth','scope-expired','network','dns','nonpublic','upstream','component','unsupported','format','empty','other')

function New-CinemaSiteObservation([int]$Number,[int]$Position) {
    # All maps are sets. Never combine counters from separate decoder observations.
    [pscustomobject]@{ Input=$Number; Position=$Position; Tried=@{}; Passed=@{}; Issues=@{}; Flags=@{}
        Routes=@{}; VideoRoutes=@{}; AudioRoutes=@{}; MenuCards=0; TargetLine=-1; LineRoutes=@{} }
}

function Add-CinemaSiteIssue($Site,[string]$Stage,[string]$Cause) {
    $Site.Issues["$Stage|$Cause"]=$true
    if ($Cause -eq 'timeout') { $Site.Flags.Timeout=$true }
    if ($Cause -eq 'interaction') { $Site.Flags.Interaction=$true }
}

function Get-CinemaProbeCause([hashtable]$Values) {
    if ($Values['gap']) { return $Values['gap'] }
    if ($Values['document'] -in 'PAGE','DATA','LOGIN','RIGHTS','EXPIRED' -and $Values['followed'] -ne 'true') {
        return 'document-'+$Values['document'].ToLowerInvariant()
    }
    if ($Values.ContainsKey('interaction') -or $Values['error'] -in 'SiteCatalogInteractionException','SitePlaybackInteractionException') { return 'interaction' }
    if ($Values.ContainsKey('timeout') -or $Values['cause'] -eq 'timeout' -or $Values['error'] -match 'timeout') { return 'timeout' }
    if ($Values['failedHttp'] -match '^[1-5][0-9]{2}$') { return 'http-' + $Values['failedHttp'] }
    if ($Values['cause'] -cmatch '^uz-(TYPE|REF|SYNTAX|RANGE|URI|JSON|UNDEF|NOTFN|MAP|GET|CHILD|PARENT|NEXT|TRIM|MATCH|SPLIT|REPLACE|FIND|TEXT|ATTR|NOHTML|ATTRMISS|ATTRINDEX|ATTRNODE|ATTRREAD|ATTRCALL|ATTRDATA|DATACHILD|HTML|REMOVE|CLONE|SELECT|URL|BUFFER|LIST|CLASS|METHOD|OPTIONS|DOM|MESSAGE|TOAST|ENV|SNIFF|SNIFFORIGIN|SNIFFOPTIONS|SNIFFMULTI|SNIFFHEADER|SNIFFUA|SNIFFSCRIPT|SNIFFPAGE|PAGE(?:SCOPE|ADDRESS|ORIGIN|FETCH|HTTP|REDIRECT|BODY|TYPE|LOGIN|RIGHTS|EXPIRED|FORM|FRAME|NOPLAYER|SCRIPT|PLAYERS|NOSOURCE|SOURCES|MEDIA)|AUDIO|MISSING|FORMAT|FILTER|PLAYER|UPSTREAM|UNKNOWN|BIND)-H(0|[1-5][0-9]{2})$') { return $Values['cause'] }
    if ($Values['cause'] -cmatch '^dir-(pipe-empty|init-interrupted|process|provider-dependency|archive|native|native-abi|native-conflict|native-version|native-missing|native-dependency|native-jni|native-namespace|native-format|storage|permission|missing|dependency|contract|init|parameter|query|starting|update|verification)$') { return $Values['cause'] }
    if ($Values['cause'] -in $causes -and $Values['cause'] -ne 'other') { return $Values['cause'] }
    switch -Regex ($Values['error']) {
        '^UnknownHostException$' { return 'dns-or-public-address' }
        '^SSL.*Exception$' { return 'tls' }
        'NETWORK|ConnectException|SocketException|NoRouteToHostException' { return 'network' }
        '^IOException$' { return 'io' }
        'DECOD|PARSING|FORMAT|UNSUPPORTED|MALFORMED' { return 'codec-or-format' }
        'BAD_HTTP_STATUS' { return 'http-error' }
        'UnsatisfiedLinkError' { return 'native' }
        'NoClassDefFoundError|ClassNotFoundException' { return 'dependency' }
    }
    'other'
}

function Add-CinemaSiteObservation($Site,[hashtable]$Values,[int]$Sample) {
    $v=$Values
    if ($v['document'] -in 'PAGE','DATA','LOGIN','RIGHTS','EXPIRED') {
        $Site.Flags["Document-$($v['document'])"]=$true
        if ($v['followed'] -eq 'true') { $Site.Flags.Followed=$true }
    }
    if ($v['skip'] -in 'foreground','metered') {
        $Site.Flags.DecodeSkipped=$true
        Add-CinemaSiteIssue $Site Decode ("skip-"+$v['skip'])
        return
    }
    if ($v['review'] -eq 'script') {
        $Site.Flags.NeedsReview=$true
        return
    }
    if ($v['gap']) {
        $flag=switch ($v['gap']) {
            'missing-search' { 'MissingSearch' }
            'empty-search' { 'EmptySearch' }
            'missing-player' { 'MissingPlayer' }
            'empty-player' { 'EmptyPlayer' }
            'guarded-player' { 'GuardedPlayer' }
        }
        $Site.Flags[$flag]=$true
        if ($v['directId'] -eq 'true' -and $v['gap'] -in 'missing-player','empty-player') {
            $Site.Flags.DirectEpisode=$true
        }
    }
    if ($v['tool'] -in 'Push','Cloud','Server','Files') {
        $Site.Flags.HostTool=$true
        $Site.Flags["tool-$($v['tool'])"]=$true
        return
    }
    if ($v.ContainsKey('catalog-only')) { $Site.Flags.NoSample=$true }
    if ($v['enabled'] -eq 'true') { $Site.Flags.Enabled=$true }
    if ([long]$v['actions'] -gt 0) { $Site.Flags.Actions=$true }
    if ([long]$v['folders'] -gt 0) { $Site.Flags.Folders=$true }
    if ([long]$v['cards'] -gt 0) { $Site.Flags.DrilledCards=$true }
    if ($v.ContainsKey('phase') -or $v.ContainsKey('interaction')) {
        # interaction=false means the response already contains the dialog.
        if ($v['interaction'] -eq 'false') { $Site.Flags.Presentation=$true }
        if ($v['interaction'] -eq 'true') { $Site.Flags.Command=$true }
        $stage=if ($v['phase']) { $phaseMap[$v['phase']] } elseif ($v.ContainsKey('line')) { 'Resolve' }
        if ($stage) {
            $Site.Tried[$stage]=$true
            $cause=Get-CinemaProbeCause $v
            if ($stage -eq 'Home') {
                $Site.Tried.Recommendations=$true
                Add-CinemaSiteIssue $Site Recommendations $cause
            }
            Add-CinemaSiteIssue $Site $stage $cause
        } else { $Site.Flags.Unclassified=$true }
    }
    foreach ($key in 'home','refreshed','category','opening','filter','entries','search','detail','lines','episodes','menu') {
        if (!$v.ContainsKey($key)) { continue }
        if ($key -eq 'filter' -and $v['filter'] -eq 'none') { $Site.Flags.NoFilter=$true; continue }
        $n=[long]$v[$key]
        if ($n -lt 0 -and $key -in 'search','category') {
            $Site.Flags["Skip$key"]=$true
            continue
        }
        if ($key -eq 'entries' -and !$v.ContainsKey('depth')) { continue }
        $stage=switch ($key) {
            'refreshed' {'Refresh'}
            'entries' {'Folder'}
            default { $key.Substring(0,1).ToUpperInvariant()+$key.Substring(1) }
        }
        $Site.Tried[$stage]=$true
        if ($key -eq 'home') {
            $Site.Tried.Recommendations=$true
            if ($n -gt 0) { $Site.Passed.Recommendations=$true }
            elseif ($n -eq 0) { Add-CinemaSiteIssue $Site Recommendations 'empty-result' }
            if ([long]$v['classes'] -gt 0) { $Site.Flags.Classes=$true }
        }
        if ($key -eq 'filter' -and $n -ge 0) {
            $Site.Flags.FilterReply=$true
            if ($v['changed'] -eq 'true') { $Site.Flags.FilterChanged=$true }
        }
        if ($key -eq 'search' -and $n -ge 0) { $Site.Flags.SearchReply=$true }
        if ($key -eq 'menu') { $Site.MenuCards=[math]::Max([int]$Site.MenuCards,[int]$n) }
        if ($n -gt 0 -or ($key -in 'home','refreshed' -and [long]$v['classes'] -gt 0)) {
            $Site.Passed[$stage]=$true
        } elseif ($n -eq 0) {
            Add-CinemaSiteIssue $Site $stage 'empty-result'
        }
    }
    if ($v.ContainsKey('resolved')) {
        $Site.Tried.Resolve=$true
        if ($v['cloud'] -eq 'true') { Add-CinemaSiteIssue $Site Resolve 'share-only' }
        elseif ($v['resolved'] -eq 'true' -and $v['cloud'] -eq 'false') {
            $Site.Passed.Resolve=$true
            $route=if ($v['route'] -in 'direct','secure','http','local','other') { $v['route'] } else { 'unknown' }
            $Site.Routes[$route]=$true
            if ($v.ContainsKey('line')) { $Site.LineRoutes[$v['line']]=$route }
        } else { Add-CinemaSiteIssue $Site Resolve 'not-web' }
    }
    if ($v.ContainsKey('retryFrom')) {
        # The instrumented recovery loop can emit this even without a final decoder verdict.
        $Site.Tried.Decode=$true
        $Site.Flags.Retried=$true
        $Site.TargetLine=[int]$v['to']
        Add-CinemaSiteIssue $Site Decode 'retry-original-unknown'
    }
    if (!$v.ContainsKey('decode')) { return }
    $Site.Tried.Decode=$true
    if ($v['live'] -eq 'true') { $Site.Flags.Live=$true }
    $httpOk=$v.ContainsKey('failedHttp') -and [int]$v['failedHttp'] -eq 0
    $documentBlocked=$v['document'] -in 'PAGE','DATA','LOGIN','RIGHTS','EXPIRED' -and $v['followed'] -ne 'true'
    $clean=$v['error'] -ceq 'none' -and $httpOk -and !$documentBlocked -and !$v.ContainsKey('timeout')
    $av=$clean -and $v['decode'] -ceq 'ok' -and [long]$v['frames'] -ge 6 -and [long]$v['audio'] -ge 12 -and [long]$v['pos'] -ge $Sample
    $audio=$clean -and $v['decode'] -ceq 'audio' -and $v['frames'] -eq '0' -and [long]$v['audio'] -ge 12 -and [long]$v['pos'] -ge [math]::Max(1300,$Sample)
    if ([long]$v['stalls'] -gt 0) { $Site.Flags.Stalled=$true }
    if ([long]$v['dropped'] -gt 0) { $Site.Flags.Dropped=$true }
    if ($av -or $audio) {
        $Site.Passed.Decode=$true
        $route='unknown'
        if ($v.ContainsKey('line') -and [int]$v['line'] -eq $Site.TargetLine) {
            $route='recovery'
            $Site.Flags.Recovered=$true
        } elseif ($v.ContainsKey('line') -and $Site.LineRoutes.ContainsKey($v['line'])) { $route=$Site.LineRoutes[$v['line']] }
        if ($av) { $Site.Flags.AV=$true; $Site.VideoRoutes[$route]=$true }
        else { $Site.Flags.Audio=$true; $Site.AudioRoutes[$route]=$true }
    } else {
        $reason=if (!$clean) { Get-CinemaProbeCause $v }
        elseif ([long]$v['pos'] -lt $Sample -or ($v['decode'] -eq 'audio' -and [long]$v['pos'] -lt 1300)) { 'short-playback' }
        elseif ($v['decode'] -eq 'ok' -and [long]$v['audio'] -lt 12) { 'insufficient-audio' }
        elseif ($v['decode'] -eq 'ok' -and [long]$v['frames'] -lt 6) { 'insufficient-frames' }
        else { 'decode-incomplete' }
        Add-CinemaSiteIssue $Site Decode $reason
    }
}

function Read-CinemaSiteLines([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { return }
    $file=Get-Item -LiteralPath $Path
    if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint -or $file.Length -gt 64MB) {
        throw '不读取链接或超限报告。'
    }
    Get-Content -LiteralPath $file.FullName -Encoding UTF8
}

function Read-CinemaSiteBatch([string]$Name,[int]$FallbackSample) {
    $directory=Get-Item -LiteralPath (Join-Path $ResultsRoot $Name)
    if (!$directory.PSIsContainer -or $directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '需要普通批次目录。' }
    $warnings=[Collections.Generic.List[string]]::new()
    $inventory=@{}
    $groups=@{}
    $files=@{}
    $sites=@{}
    $raw=$null
    $repos=$null
    $failed=$null
    $inspectDone=$false
    $dropped=0
    $diagnostics=0
    $unlisted=0
    $invalidInventory=$false
    $inspection=@(Read-CinemaSiteLines (Join-Path $directory.FullName 'input-0.txt'))
    foreach ($row in $inspection) {
        if ($row -cmatch '^repos=(\d{1,3}) failed=(\d{1,3}) raw=(\d{1,7})$') {
            if ($null -ne $repos) { $invalidInventory=$true }
            $repos=[int]$Matches[1]; $failed=[int]$Matches[2]; $raw=[int]$Matches[3]
        } elseif ($row -cmatch '^input=([1-9]|1[0-2]) groups=(\d{1,3}) unread=(\d{1,3}) live=(\d{1,6}) uz=(\d{1,6})$') {
            $num=[int]$Matches[1]
            if ($groups.ContainsKey($num)) { throw "输入 $num 存在重复的子仓清单。" }
            $groups[$num]=@{ Groups=[int]$Matches[2]; Unread=[int]$Matches[3]; Live=[int]$Matches[4]; Uz=[int]$Matches[5] }
            if ((!$Repository -or $num -in $Repository) -and $groups[$num].Groups -gt 0 -and $groups[$num].Unread) {
                $warnings.Add("输入 $num 有 $($groups[$num].Unread) 个分支未读取，覆盖率只以实际读取的入口为分母。")
            }
        } elseif ($row -cmatch '^instrumentation=complete$') {
            if ($inspectDone) { $invalidInventory=$true }
            $inspectDone=$true
        }
        elseif ($row -cmatch '^input=([1-9]|1[0-2]) all=(\d{1,6}) direct=(\d{1,6}) csp=(\d{1,6})/(\d{1,6}) scripts=(\d{1,6})$') {
            $num=[int]$Matches[1]
            if ($inventory.ContainsKey($num)) { throw "仓 $num 的清单记录重复，无法判定分母。" }
            $inventory[$num]=[pscustomobject]@{ Expected=[int]$Matches[2]; Direct=[int]$Matches[3]
                CspNames=[int]$Matches[4]; Csp=[int]$Matches[5]; Scripts=[int]$Matches[6]; Shape=$row
                Manifest=$null; Stable=$true; Branches=$null }
        } elseif ($row -cmatch '^input=([1-9]|1[0-2]) manifest=') {
            if ($row -cnotmatch '^input=(?:[1-9]|1[0-2]) manifest=[0-9a-f]{16} sites=\d{1,6}$') {
                $dropped++; $invalidInventory=$true
            }
        } elseif ($row -cnotmatch '^unique=\d+, authorized=\d+$') { $dropped++ }
    }
    # Inventories and scenario files can be written in either order.
    foreach ($row in $inspection) {
        if ($row -cmatch '^input=([1-9]|1[0-2]) manifest=([0-9a-f]{16}) sites=(\d{1,6})$') {
            $inv=$inventory[[int]$Matches[1]]
            if (!$inv) { $dropped++; $invalidInventory=$true; continue }
            if ($inv.Expected -ne [int]$Matches[3] -or ($inv.Manifest -and $inv.Manifest -ne $Matches[2])) { $inv.Stable=$false }
            $inv.Manifest=$Matches[2]
        }
    }
    $count=0
    foreach ($num in $inventory.Keys) {
        $inv=$inventory[$num]
        $inv.Branches=$groups[$num]
        $count+=$inv.Expected
        if ($inv.Direct + $inv.Csp -gt $inv.Expected -or $inv.CspNames -gt $inv.Csp -or
            $inv.Scripts -gt $inv.Expected -or ($inv.Branches -and !$inv.Branches.Groups -and $inv.Expected)) {
            $inv.Stable=$false
        }
    }
    $reportedInputs=[int]$repos+[int]$failed
    $denseInputs=!@(@($inventory.Keys)+@($groups.Keys) | Where-Object { $_ -gt $reportedInputs }).Count
    $inventoryValid=$inspectDone -and !$invalidInventory -and $null -ne $repos -and $reportedInputs -in 1..12 -and
        $repos -eq $inventory.Count -and $count -eq $raw -and
        @($groups.Keys | Where-Object { !$inventory.ContainsKey($_) }).Count -le [int]$failed
    if (!$inventoryValid) {
        $warnings.Add('清单未完成或合计不一致，覆盖分母仅含可核对的清单行。')
    }
    # Validate the original totals before selecting a subset. A filtered report
    # never makes a malformed inventory comparable or fabricates missing rows.
    if ($Repository) {
        foreach ($num in @($inventory.Keys)) {
            if ($num -notin $Repository) { $inventory.Remove($num) }
        }
        $repos=$inventory.Count
        $failed=0
        foreach ($num in $Repository) {
            if ($inventory.ContainsKey($num)) { continue }
            if (($groups[$num] -and !$groups[$num].Groups -and $groups[$num].Unread) -or
                ($inventoryValid -and $denseInputs -and $num -le $reportedInputs)) { $failed++ }
            else { $unlisted++ }
        }
        $count=0
        foreach ($inv in $inventory.Values) { $count+=$inv.Expected }
        $raw=if ($inventoryValid) { $count } else { $null }
    }
    if ($failed) { $warnings.Add("清单读取失败 $failed 仓，未读出的入口数量未知。") }
    if ($unlisted) { $warnings.Add("有 $unlisted 个指定输入未出现在可核对清单中，不能推断为读取失败。") }
    $legacySample=@()
    $legacyOrder=@()
    foreach ($num in 1..12) {
        if ($Repository -and $num -notin $Repository) { continue }
        $lines=@(Read-CinemaSiteLines (Join-Path $directory.FullName "input-$num.txt"))
        $inv=$inventory[$num]
        if (!$Repository -and !$inv -and !$lines.Count -and !$groups[$num] -and
            (!$denseInputs -or $num -gt $reportedInputs)) { continue }
        $file=[pscustomobject]@{ Input=$num; Expected=if($inv){$inv.Expected}else{$null}; ScenarioSites=$null; State='missing'
            Match='absent'; Complete=$false; Comparable=$false; Manifest=$null; SampleMs=$null; Item=$null
            Line=$null; Recover=$null; Decode=$null; SampleSource='unknown'; Matched=$false
            ScenarioGroups=$null; ScenarioUnread=$null; ScenarioVerified=$false }
        $files[$num]=$file
        if (!$lines.Count) { continue }
        $file.State='partial'
        $ok=$false
        $manifestSites=$null
        $file.SampleMs=$FallbackSample
        $file.SampleSource='argument'
        $conflict=$false
        $duplicateSample=$false
        foreach ($row in $lines) {
            if ($row -cmatch '^repos=(\d{1,3}) failed=(\d{1,3}) sites=(\d{1,6})$') {
                $conflict=$conflict -or $null -ne $file.ScenarioSites
                $file.ScenarioSites=[int]$Matches[3]
                $children=[int]$Matches[1]
                $missing=[int]$Matches[2]
                $file.ScenarioGroups=$children
                $file.ScenarioUnread=$missing
                $ok=if ($inv -and $inv.Branches) {
                    $children -gt 0 -and $children -eq $inv.Branches.Groups -and $missing -eq $inv.Branches.Unread
                } else { $children -eq 1 -and $missing -eq 0 }
                if ($missing) { $warnings.Add("输入 $num 的本次场景有 $missing 个分支未读取。") }
            } elseif ($row -cmatch '^input=([1-9]|1[0-2]) manifest=([0-9a-f]{16}) sites=(\d{1,6})$') {
                $conflict=$conflict -or [int]$Matches[1] -ne $num -or ($file.Manifest -and
                    ($file.Manifest -ne $Matches[2] -or $manifestSites -ne [int]$Matches[3]))
                $file.Manifest=$Matches[2]
                $manifestSites=[int]$Matches[3]
            } elseif ($row -cmatch '^input=\d+ manifest=|^repos=') {
                $dropped++; $conflict=$true
            } elseif ($row -cmatch '^sampleMs=(\d{4,6}) item=(\d{1,2}) line=(-?\d{1,3}) recover=(true|false) decode=(true|false)$') {
                if ($file.SampleSource -eq 'recorded') { $duplicateSample=$true; continue }
                $file.SampleMs=[int]$Matches[1]
                $file.Item=[int]$Matches[2]; $file.Line=[int]$Matches[3]
                $file.Recover=$Matches[4] -eq 'true'; $file.Decode=$Matches[5] -eq 'true'
                if ($file.SampleMs -lt 1150 -or $file.SampleMs -gt 120000) { throw "仓 $num 的解码时长参数无效。" }
                if ($file.Item -gt 63 -or $file.Line -lt -1 -or $file.Line -gt 255) { throw "仓 $num 的探测位置参数无效。" }
                $file.SampleSource='recorded'
            } elseif ($row -cmatch '^sampleMs=') { throw "仓 $num 的运行参数无效，请检查报告版本。" }
            elseif ($row -ceq 'instrumentation=complete') {
                if ($file.Complete) { $conflict=$true }
                $file.Complete=$true
            }
            elseif ($row -cnotmatch '^input=\d+ position=') { $dropped++ }
        }
        if ($file.SampleSource -eq 'argument') { $legacySample+=$num }
        if ($duplicateSample) {
            # A concatenated file has no authoritative sample duration or line.
            # Do not accept its decoder rows under a shorter, conflicting limit.
            $file.State='conflict'; $file.Match='changed'; $file.SampleSource='conflict'
            $file.SampleMs=$file.Item=$file.Line=$file.Recover=$file.Decode=$null
            $warnings.Add("仓 $num 有多份探测参数，无法分隔场景，未用于计数。")
            continue
        }
        if ($file.Complete) { $file.State='complete' }
        if (!$ok -and !$file.ScenarioGroups) { $file.State='unavailable' }
        foreach ($row in $lines) {
            if ($row -cnotmatch '^input=(\d{1,2}) position=(\d{1,6}) (.{1,2048})$') {
                if ($row -cmatch '^input=\d+ position=') { $dropped++ }
                continue
            }
            $number=[int]$Matches[1]
            $pos=[int]$Matches[2]
            $payload=$Matches[3]
            # Player and script inspection diagnostics carry no execution
            # evidence. Do not emit the receipt or let its index affect coverage.
            if ($payload -cmatch '^line=\d{1,4} p=(?:true|false) jx=(?:true|false) targets=\d{1,5} kind=(?:own|proxy|media|external|private|unsupported|none) empty=(?:true|false) denied=(?:true|false) rules=\d{1,5}$' -or
                $payload -cmatch '^runtime=(?:uz|script|component|protocol) settings=(?:true|false)$' -or
                $payload -cmatch '^(?:(?:detailShape|playerShape)=[01]{16}|receipt=[0-9a-f]{64} bytes=\d{1,7} methods=[01]{7} features=[01]{8}(?: shape=[01]{24})?|inspection=(?:dns|tls|connect|auth|removed|throttled|redirect|nonpublic|network|failed|timeout|protected|disabled|home|instance|section|interface|unsupported))$') {
                $diagnostics++
                continue
            }
            if ($number -ne $num -or $pos -ge 65536 -or ($null -ne $file.ScenarioSites -and $pos -ge $file.ScenarioSites)) {
                $dropped++; $conflict=$true; continue
            }
            $entry=@{}
            foreach ($part in $payload.Split(' ',[StringSplitOptions]::RemoveEmptyEntries)) {
                if ($entry.ContainsKey($part.Split('=',2)[0])) { $entry.Clear(); break }
                if ($part -cin 'timeout','catalog-only') { $entry[$part]=$true }
                elseif ($part -cmatch '^(home|homeMs|classes|refreshed|category|opening|filter|actions|folders|search|detail|lines|episodes|line|qualities|totalMs|frames|audio|pos|stalls|dropped|failedHttp|retryFrom|to|depth|entries|cards|menu)=(-?[0-9]{1,9})$' -or
                    $part -cmatch '^(changed|resolved|cloud|scoped|media|interaction|live|enabled)=(true|false)$' -or
                    $part -cmatch '^(gap)=(missing-search|empty-search|missing-player|empty-player|guarded-player)$' -or
                    $part -cmatch '^(document)=(none|PAGE|DATA|LOGIN|RIGHTS|EXPIRED)$' -or
                    $part -cmatch '^(followed)=(true|false)$' -or
                    $part -cmatch '^(skip)=(foreground|metered)$' -or
                    $part -cmatch '^(review)=(script)$' -or
                    $part -cmatch '^(directId)=(true)$' -or
                    $part -cmatch '^(route|tool|phase|decode|error|cause)=([a-zA-Z0-9_-]{1,64})$' -or
                    $part -cmatch '^(filter)=(none)$') { $entry[$Matches[1]]=$Matches[2] }
                else { $entry.Clear(); break }
            }
            if (!$entry.Count) { $dropped++; continue }
            if ($entry.ContainsKey('menu') -and ([int]$entry.menu -lt 0 -or [int]$entry.menu -gt 32)) {
                $dropped++; continue
            }
            if (($file.Decode -eq $false -and ($entry.ContainsKey('decode') -or
                $entry.ContainsKey('retryFrom') -or $entry['phase'] -eq 'decode')) -or
                ($file.Recover -eq $false -and $entry.ContainsKey('retryFrom'))) {
                $dropped++; $conflict=$true; continue
            }
            if (($entry.ContainsKey('phase') -or $entry.ContainsKey('interaction')) -and
                $payload -cmatch '(?:^| )(?:home|refreshed|category|opening|filter|search|detail|menu|resolved|decode|review|skip)=') {
                $dropped++; continue
            }
            # Counters such as lines, entries and frames also occur in
            # diagnostics. They need their owning observation to prove a visit.
            if (!$entry.ContainsKey('detail')) { $entry.Remove('lines'); $entry.Remove('episodes') }
            if (!$entry.ContainsKey('depth')) { $entry.Remove('entries') }
            if ($entry['tool'] -notin 'Push','Cloud','Server','Files' -and !$entry.ContainsKey('interaction') -and
                !$entry.ContainsKey('phase') -and !$entry.ContainsKey('gap') -and
                !($entry.ContainsKey('retryFrom') -and $entry.ContainsKey('to')) -and
                $payload -cnotmatch '(?:^| )(?:home|refreshed|category|opening|filter|search|detail|menu|resolved|decode|review|skip)=' -and
                !$entry.ContainsKey('entries') -and !$entry.ContainsKey('catalog-only')) {
                $diagnostics++; continue
            }
            $id="$num/$pos"
            if (!$sites.ContainsKey($id)) { $sites[$id]=New-CinemaSiteObservation $num $pos }
            Add-CinemaSiteObservation $sites[$id] $entry $file.SampleMs
        }
        $file.ScenarioVerified=(!$conflict -and $file.ScenarioGroups -gt 0 -and $file.Manifest -and
            $null -ne $manifestSites -and $manifestSites -eq $file.ScenarioSites)
        if (!$inv) { $file.Match='no-inventory' }
        elseif (!$ok) { $file.Match=if ($file.ScenarioVerified) { 'changed' } else { 'no-scenario' } }
        elseif ($conflict -or !$inv.Stable -or $inv.Expected -ne $file.ScenarioSites -or
            ($null -ne $manifestSites -and $manifestSites -ne $inv.Expected) -or
            ($inv.Manifest -and $file.Manifest -and $inv.Manifest -ne $file.Manifest)) { $file.Match='changed' }
        else {
            $file.Matched=$true
            $file.Comparable=$inventoryValid
            if ($inv.Manifest -and $file.Manifest) { $file.Match='verified' }
            else { $file.Match='position-only'; $legacyOrder+=$num }
        }
        if (!$file.Matched) { $warnings.Add("仓 $num 的清单与场景无法对齐，保留独立数据，排除跨批合并。") }
        if (!$file.Complete) { $warnings.Add("仓 $num 的测试未结束，仅统计已观察的记录。") }
    }
    if ($legacyOrder.Count) { $warnings.Add("仓 $($legacyOrder -join ',') 缺少完整顺序指纹，同数重排无法识别。") }
    if ($legacySample.Count) { $warnings.Add("仓 $($legacySample -join ',') 为历史报告，采样时长按 $FallbackSample ms 核验。") }
    if ($dropped) { $warnings.Add("有 $dropped 行无法按脱敏字段识别，未用于计数。") }
    [pscustomobject]@{ Name=$Name; Inventory=$inventory; Files=$files; Sites=$sites; Warnings=$warnings
        InspectDone=$inventoryValid; Expected=$count; Raw=$raw; Repositories=$repos; Failed=$failed
        Unlisted=$unlisted; Diagnostics=$diagnostics; Dropped=$dropped }
}

function Get-CinemaPercent([int]$Count,[int]$Denominator) {
    if ($Denominator -gt 0) { [math]::Round(100.0*$Count/$Denominator,1) }
}

function Add-CinemaFollowup([hashtable]$Queue,[int]$Number,[int]$Position,[int]$Priority,[string]$Task) {
    $key="$Number/$Task"
    if (!$Queue.ContainsKey($key)) {
        $Queue[$key]=[pscustomobject]@{ Input=$Number; Priority=$Priority; Task=$Task; Positions=[Collections.Generic.SortedSet[int]]::new() }
    }
    if ($Position -ge 0) { $null=$Queue[$key].Positions.Add($Position) }
}

function Get-CinemaSiteSummary($Run) {
    $rows=@($Run.Sites.Values)
    $flags=@{}
    $issues=@{}
    $routes=@{}
    $tasks=@{}
    $table=@{}
    $coverage=0
    $decodeSkipped=0
    $sampledCards=0
    foreach ($key in $stages.Keys) {
        $table[$key]=[pscustomobject]@{ Code=$key; Stage=$stages[$key]; Attempted=0; Success=0; Percent=$null; Unverified=0; Timeout=0; Interaction=0 }
    }
    foreach ($site in $rows) {
        $num=$site.Input
        $pos=$site.Position
        foreach ($key in $site.Flags.Keys) { $flags[$key]=1+[int]$flags[$key] }
        if ($site.Flags['Audio'] -and !$site.Flags['AV']) { $flags.AudioOnly=1+[int]$flags['AudioOnly'] }
        if ($site.Flags['DecodeSkipped'] -and !$site.Tried['Decode']) { $decodeSkipped++ }
        $sampledCards+=$site.MenuCards
        foreach ($key in $site.Tried.Keys) {
            $table[$key].Attempted++
            if ($site.Passed[$key]) { $table[$key].Success++ }
            if ($site.Issues["$key|timeout"]) { $table[$key].Timeout++ }
            if ($site.Issues["$key|interaction"]) { $table[$key].Interaction++ }
        }
        foreach ($key in $site.Issues.Keys) {
            $stage,$why=$key.Split('|')
            if (!$issues.ContainsKey($key)) {
                $issues[$key]=[pscustomobject]@{ Stage=$stage; Cause=$why; Sites=0; Unverified=0; NotAttempted=0 }
            }
            $issues[$key].Sites++
            if (!$site.Tried[$stage]) { $issues[$key].NotAttempted++ }
            elseif (!$site.Passed[$stage]) { $issues[$key].Unverified++ }
        }
        foreach ($field in 'Routes','VideoRoutes','AudioRoutes') {
            foreach ($route in $site.$field.Keys) {
                if (!$routes.ContainsKey($route)) {
                    $routes[$route]=[pscustomobject]@{ Route=$route; Resolved=0; AV=0; Audio=0 }
                }
                if ($field -eq 'Routes') { $routes[$route].Resolved++ }
                elseif ($field -eq 'VideoRoutes') { $routes[$route].AV++ }
                else { $routes[$route].Audio++ }
            }
        }
        if (!$Run.Files[$num].Matched -or $site.Flags['HostTool']) { continue }
        if ($site.Flags['DecodeSkipped'] -and !$site.Tried['Decode']) {
            Add-CinemaFollowup $tasks $num $pos 1 '恢复前台及非计费网络后复测，跳过不能计解码通过'
        }
        if ($site.Flags['NeedsReview'] -and !$site.Tried.Count) {
            Add-CinemaFollowup $tasks $num $pos 6 '脚本需核对并授权，尚未执行'
            continue
        }
        if ($site.Tried['Menu'] -or $site.Flags['Actions']) {
            Add-CinemaFollowup $tasks $num $pos 6 '在手机核对菜单、表单和设置重读，不能自动提交'
        }
        if ($site.Tried['Menu']) { continue }
        if ($site.Flags['Recovered']) { Add-CinemaFollowup $tasks $num $pos 5 '关闭自动换线单测原线路，保留恢复结果' }
        if ($site.Tried['Filter'] -and !$site.Passed['Filter']) {
            Add-CinemaFollowup $tasks $num $pos 4 '复核筛选字段和条件，区分空结果与请求失败'
        }
        if ($site.Tried['Search'] -and !$site.Passed['Search'] -and !$site.Flags['MissingSearch']) {
            $task=if ($site.Flags['SearchReply']) { '换用站内已确认的标题核验搜索命中' }
                else { '单独复核搜索端点的故障和授权要求' }
            Add-CinemaFollowup $tasks $num $pos 5 $task
        }
        if ($site.Passed['Decode']) { continue }
        $blocked=@($site.Issues.Keys | Where-Object { $_ -match '\|(auth|interaction|guarded-player)$' -and !$site.Passed[$_.Split('|')[0]] })
        if ($blocked.Count) {
            Add-CinemaFollowup $tasks $num $pos 3 '需交互或账号核验，单独在已授权环境复验'
        } elseif ($site.Issues['Resolve|missing-player']) {
            Add-CinemaFollowup $tasks $num $pos 2 '组件未实现播放解析，核对分集是否提供完整公开媒体直链'
        } elseif ($site.Issues['Resolve|no-address'] -or $site.Issues['Resolve|empty-player']) {
            Add-CinemaFollowup $tasks $num $pos 1 '复核无地址的原站解析，记录所选线路和分集'
        } elseif ($site.Tried['Decode']) {
            $task=if ($site.Issues['Decode|timeout']) { '单并发复验解码超时，检查等待与起播' }
                elseif (@($site.Issues.Keys -like 'Decode|http-*').Count) { '核对媒体 HTTP 状态和原线路，另测同集换线' }
                elseif ($site.Issues['Decode|insufficient-audio']) { '延长到至少 8 秒，核对原流是否含音轨及音频输出' }
                elseif ($site.Issues['Decode|insufficient-frames']) { '核对视频轨、首帧和持续出帧' }
                elseif ($site.Issues['Decode|short-playback']) { '按本批设定时长复验连续推进' }
                else { '复验解码，核对帧、音频和连续推进' }
            Add-CinemaFollowup $tasks $num $pos 1 $task
        } elseif ($site.Passed['Resolve']) {
            Add-CinemaFollowup $tasks $num $pos 2 '已有地址，带 Decode 参数补测解码'
        } elseif ($site.Flags['Timeout']) {
            Add-CinemaFollowup $tasks $num $pos 2 '降低并发，单测超时阶段'
        } elseif ($site.Tried['Resolve']) {
            Add-CinemaFollowup $tasks $num $pos 3 '核对当前线路解析、分享页或不支持的协议'
        } elseif ($site.Passed['Episodes']) {
            Add-CinemaFollowup $tasks $num $pos 3 '核对线路索引并补测解析和解码'
        } elseif ($site.Flags['NoSample'] -or $site.Tried['Detail']) {
            Add-CinemaFollowup $tasks $num $pos 4 '分类下钻或换条目，复核详情和线路'
        } else {
            Add-CinemaFollowup $tasks $num $pos 5 '核对目录响应、搜索能力和中断阶段'
        }
    }
    $groups=@(foreach ($num in ($Run.Files.Keys | Sort-Object)) {
        $file=$Run.Files[$num]
        $inv=$Run.Inventory[$num]
        $group=@($rows | Where-Object Input -eq $num)
        $hit=@{}
        foreach ($site in $group) {
            foreach ($key in $site.Passed.Keys) { $hit[$key]=1+[int]$hit[$key] }
            foreach ($key in 'AV','Timeout','HostTool','Interaction','NoSample','NeedsReview') {
                if ($site.Flags[$key]) { $hit[$key]=1+[int]$hit[$key] }
            }
            if ($site.Flags['Audio'] -and !$site.Flags['AV']) { $hit.Audio=1+[int]$hit['Audio'] }
            if ($site.Tried['Decode']) { $hit.Attempts=1+[int]$hit['Attempts'] }
            elseif ($site.Flags['DecodeSkipped']) { $hit.Skipped=1+[int]$hit['Skipped'] }
        }
        $covered=if ($file.Matched) { $group.Count } else { 0 }
        $coverage+=$covered
        if (!$inv -or $file.State -in 'missing','unavailable' -or !$file.Matched) {
            $task=if ($file.State -eq 'missing' -and $inv) { '整仓尚无观测，按清单分批补测' }
                else { '重取清单，核对库存和场景是否一致' }
            Add-CinemaFollowup $tasks $num -1 0 $task
        } elseif ($inv.Expected -gt $group.Count) {
            for ($pos=0;$pos -lt [math]::Min($inv.Expected,65536);$pos++) {
                if (!$Run.Sites.ContainsKey("$num/$pos")) { Add-CinemaFollowup $tasks $num $pos 0 '补测未覆盖位置' }
            }
            if ($inv.Expected -gt 65536) { Add-CinemaFollowup $tasks $num -1 0 '仓库超过当前探针的位置范围，核对余下入口' }
        }
        [pscustomobject]@{
            Input=$num; Expected=$file.Expected; Observed=$group.Count; State=$file.State; Inventory=$file.Match
            Covered=$covered; CoveragePercent=Get-CinemaPercent $covered $file.Expected
            ScenarioVerified=$file.ScenarioVerified
            ScenarioGroups=$file.ScenarioGroups; ScenarioUnread=$file.ScenarioUnread
            ScenarioPercent=if ($file.ScenarioVerified -and $file.ScenarioSites -gt 0) {
                Get-CinemaPercent $group.Count $file.ScenarioSites
            }
            Home=[int]$hit['Home']; Category=[int]$hit['Category']; Filter=[int]$hit['Filter']; Search=[int]$hit['Search']
            Detail=[int]$hit['Detail']; Resolve=[int]$hit['Resolve']; AV=[int]$hit['AV']; Audio=[int]$hit['Audio']
            DecodeAttempted=[int]$hit['Attempts']; DecodeSucceeded=[int]$hit['Decode']
            DecodeUnverified=([int]$hit['Attempts']-[int]$hit['Decode']); DecodeSkipped=[int]$hit['Skipped']
            Menu=[int]$hit['Menu']; Tools=[int]$hit['HostTool']; Timeout=[int]$hit['Timeout']; Interactions=[int]$hit['Interaction']
            Review=[int]$hit['NeedsReview']; CatalogOnly=[int]$hit['NoSample']; ScenarioSites=$file.ScenarioSites; Complete=$file.Complete
            Direct=if($inv){$inv.Direct}; Csp=if($inv){$inv.Csp}; Scripts=if($inv){$inv.Scripts}
            Groups=if($inv -and $inv.Branches){$inv.Branches.Groups}; Unread=if($inv -and $inv.Branches){$inv.Branches.Unread}
            Live=if($inv -and $inv.Branches){$inv.Branches.Live}; Uz=if($inv -and $inv.Branches){$inv.Branches.Uz}
            SampleMs=$file.SampleMs; SampleSource=$file.SampleSource; Item=$file.Item; Line=$file.Line; Recover=$file.Recover; Decode=$file.Decode
        }
    })
    foreach ($r in $table.Values) {
        $r.Unverified=$r.Attempted-$r.Success
        $r.Percent=Get-CinemaPercent $r.Success $r.Attempted
    }
    $targets=@(foreach ($task in ($tasks.Values | Sort-Object Priority,Input,Task)) {
        [pscustomobject]@{ Input=$task.Input; Task=$task.Task; Positions=@($task.Positions) }
    })
    $summary=[pscustomobject]@{
        Name=$Run.Name; InventoryComplete=($Run.InspectDone -and !$Run.Failed -and
            !$Run.Unlisted -and !@($Run.Inventory.Values | Where-Object { !$_.Stable -or
                ($_.Branches -and $_.Branches.Unread) }).Count)
        Repositories=$Run.Repositories; FailedRepositories=$Run.Failed; UnlistedRepositories=$Run.Unlisted
        Inventory=$Run.Expected; RawInventory=$Run.Raw; Observed=$rows.Count; Covered=$coverage
        Unmatched=($rows.Count-$coverage); Uncovered=($Run.Expected-$coverage)
        CoveragePercent=Get-CinemaPercent $coverage $Run.Expected
        DecodeAttempted=$table.Decode.Attempted; AV=[int]$flags['AV']; AudioOnly=[int]$flags['AudioOnly']
        DecodeSucceeded=$table.Decode.Success; DecodePercent=$table.Decode.Percent
        DecodeNotAttempted=($rows.Count-$table.Decode.Attempted)
        DecodeSkipped=$decodeSkipped
        DecodeUnverified=$table.Decode.Unverified; AVPercent=Get-CinemaPercent $flags['AV'] $table.Decode.Attempted
        TimeoutSites=[int]$flags['Timeout']; InteractionSites=[int]$flags['Interaction']
        MenuCardSamples=$sampledCards; Features=$flags; IgnoredRows=$Run.Dropped; DiagnosticRows=$Run.Diagnostics
        Groups=$groups; Stages=@($stages.Keys | ForEach-Object { $table[$_] })
        Failures=@($issues.Values | Sort-Object @{Expression='Sites';Descending=$true},Stage,Cause)
        Routes=@($routes.Values | Sort-Object Route); Followup=$targets; Warnings=@($Run.Warnings)
    }
    if ($IncludePositions) {
        $positions=@(foreach ($site in ($rows | Sort-Object Input,Position)) {
            [pscustomobject]@{ Input=$site.Input; Position=$site.Position; Tried=@($site.Tried.Keys | Sort-Object)
                Passed=@($site.Passed.Keys | Sort-Object); Flags=@($site.Flags.Keys | Sort-Object)
                Issues=@($site.Issues.Keys | Sort-Object); MenuCardSamples=$site.MenuCards }
        })
        $summary | Add-Member -NotePropertyName Positions -NotePropertyValue $positions
    }
    $summary
}

function Merge-CinemaSiteBatches([object[]]$Runs) {
    $base=$Runs[0]
    $warnings=[Collections.Generic.List[string]]::new()
    $files=@{}
    $sites=@{}
    $hashes=@{}
    $first=@{}
    $latest=@{}
    $seenAgain=@{}
    $added=@{}
    $excluded=0
    $dropped=0
    $diagnostics=0
    foreach ($num in $base.Files.Keys) {
        $files[$num]=$base.Files[$num].PSObject.Copy()
        if (!$files[$num].Comparable -and $files[$num].State -notin 'missing','unavailable') {
            # Self-consistent scenario measurements belong to the individual
            # report only. An excluded baseline has no combined denominator.
            $files[$num].State='excluded'
            $files[$num].Matched=$false
            $files[$num].ScenarioVerified=$false
        }
        if ($base.Inventory[$num]) { $hashes[$num]=$base.Inventory[$num].Manifest }
    }
    foreach ($run in $Runs) {
        $dropped+=$run.Dropped
        $diagnostics+=$run.Diagnostics
        foreach ($num in $run.Files.Keys) {
            $inv=$run.Inventory[$num]
            $anchor=$base.Inventory[$num]
            $file=$run.Files[$num]
            $part=@($run.Sites.Values | Where-Object Input -eq $num)
            $same=$base.InspectDone -and $anchor -and $anchor.Stable -and $inv -and $inv.Stable -and $inv.Shape -ceq $anchor.Shape
            if ($same -and $anchor.Branches -and $inv.Branches) {
                foreach ($field in 'Groups','Unread','Live','Uz') {
                    if ($anchor.Branches[$field] -ne $inv.Branches[$field]) { $same=$false; break }
                }
            }
            $fingerprint=if ($inv -and $inv.Manifest) { $inv.Manifest } else { $file.Manifest }
            if ($hashes[$num] -and $fingerprint -and $hashes[$num] -ne $fingerprint) { $same=$false }
            if (!$same -or ($part.Count -and !$file.Comparable)) {
                $warnings.Add("批次 $($run.Name) 仓 $num 清单有变化或不可核对，排除 $($part.Count) 个位置。")
                $excluded+=$part.Count
                continue
            }
            if (!$part.Count) { continue }
            $merged=$files[$num]
            if ($fingerprint) { $hashes[$num]=$fingerprint }
            if ($merged.Matched -and $run.Name -ne $base.Name) {
                $merged.Complete=$merged.Complete -and $file.Complete
                $merged.ScenarioVerified=$merged.ScenarioVerified -and $file.ScenarioVerified
                foreach ($field in 'SampleMs','Item','Line','Recover','Decode') {
                    if ($merged.$field -ne $file.$field) { $merged.$field=$null; $merged.SampleSource='mixed' }
                }
            } else { $merged=$file.PSObject.Copy() }
            $merged.State=if ($merged.Complete) { 'union' } else { 'partial' }
            if ($merged.Match -ne 'verified' -or $file.Match -ne 'verified' -or !$anchor.Manifest) {
                $merged.Match='position-only'
            }
            $files[$num]=$merged
            foreach ($site in $part) {
                $id="$num/$($site.Position)"
                if (!$sites.ContainsKey($id)) { $sites[$id]=New-CinemaSiteObservation $num $site.Position }
                $sum=$sites[$id]
                foreach ($field in 'Tried','Passed','Flags','Issues','Routes','VideoRoutes','AudioRoutes') {
                    foreach ($key in $site.$field.Keys) { $sum.$field[$key]=$true }
                }
                $sum.MenuCards=[math]::Max($sum.MenuCards,$site.MenuCards)
                if ($run.Name -eq $base.Name) { $first[$id]=$site; continue }
                if ($first.ContainsKey($id)) { $seenAgain[$id]=$true } else { $added[$id]=$true }
                # Follow-up outcomes reflect the last actual attempt at that stage.
                # The best-of union above never erases an earlier failure or a later regression.
                foreach ($stage in $site.Tried.Keys) {
                    if (!$latest.ContainsKey($stage)) { $latest[$stage]=@{} }
                    $latest[$stage][$id]=[pscustomobject]@{ Row=$site; File=$file }
                }
            }
        }
    }
    # Prior deferrals stay visible as historical evidence. An actual later
    # attempt must not still be labelled as never executed in the union.
    foreach ($site in $sites.Values) {
        if ($site.Flags['NeedsReview'] -and $site.Tried.Count) {
            $site.Flags.Remove('NeedsReview')
            $site.Flags.ReviewObserved=$true
        }
        if ($site.Flags['NoSample'] -and ($site.Tried['Detail'] -or $site.Tried['Resolve'] -or $site.Tried['Decode'])) {
            $site.Flags.Remove('NoSample')
            $site.Flags.CatalogOnlyObserved=$true
        }
    }
    if (@($files.Values | Where-Object Match -eq 'position-only').Count) {
        $warnings.Add('历史报告缺指纹，仅按仓号、位置和清单数量结构近似合并。若顺序变化请用 -Separate。')
    }
    if (@($files.Values | Where-Object SampleSource -eq 'mixed').Count) {
        $warnings.Add('各轮有不同的时长、条目、线路或恢复设置。累计数只表明曾按各自条件达标，条件变化在配对比较中单列。')
    }
    if (@($files.Values | Where-Object State -eq 'partial').Count) {
        $warnings.Add('累计表包含未结束的场景，只代表读取报告时已记录的部分证据。')
    }
    if ($base.Failed) { $warnings.Add("首轮清单读取失败 $($base.Failed) 仓，未读取的仓库没有进入累计分母。") }
    if ($base.Unlisted) { $warnings.Add("首轮有 $($base.Unlisted) 个指定输入未列入清单，没有进入累计分母。") }
    $mergedRun=[pscustomobject]@{ Name='累计去重'; Inventory=$base.Inventory; Files=$files; Sites=$sites; Warnings=$warnings
        InspectDone=$base.InspectDone; Expected=$base.Expected; Raw=$base.Raw; Repositories=$base.Repositories
        Failed=$base.Failed; Unlisted=$base.Unlisted; Diagnostics=$diagnostics; Dropped=$dropped }
    $comparison=@(foreach ($code in @($stages.Keys)+@('AV')) {
        $stage=if ($code -eq 'AV') { 'Decode' } else { $code }
        $label=if ($code -eq 'AV') { '音视频同时达标' } else { $stages[$stage] }
        $pair=[pscustomobject]@{ Code=$code; Stage=$label; Paired=0; Improved=0; Regressed=0; StillPassed=0
            StillUnverified=0; FirstAttempt=0; DifferentProbe=0 }
        if ($latest[$stage]) {
            foreach ($id in $latest[$stage].Keys) {
                $next=$latest[$stage][$id]
                $old=$first[$id]
                if (!$old -or !$old.Tried[$stage]) { $pair.FirstAttempt++; continue }
                $prior=$base.Files[$old.Input]
                $current=$next.File
                $different=$stage -eq 'Decode' -and $prior.SampleMs -ne $current.SampleMs
                if ($prior.SampleSource -eq 'recorded' -and $current.SampleSource -eq 'recorded') {
                    if ($stage -in 'Detail','Lines','Episodes','Resolve','Decode' -and $prior.Item -ne $current.Item) { $different=$true }
                    if ($stage -in 'Resolve','Decode' -and ($prior.Line -ne $current.Line -or $prior.Recover -ne $current.Recover)) { $different=$true }
                }
                if ($different) { $pair.DifferentProbe++; continue }
                $pair.Paired++
                $a=if ($code -eq 'AV') { $old.Flags['AV'] } else { $old.Passed[$stage] }
                $b=if ($code -eq 'AV') { $next.Row.Flags['AV'] } else { $next.Row.Passed[$stage] }
                if ($a -and $b) { $pair.StillPassed++ }
                elseif ($a) { $pair.Regressed++ }
                elseif ($b) { $pair.Improved++ }
                else { $pair.StillUnverified++ }
            }
        }
        $pair
    })
    [pscustomobject]@{
        Combined=Get-CinemaSiteSummary $mergedRun
        Retest=[pscustomobject]@{ Matched=$seenAgain.Count; Added=$added.Count; ExcludedObservations=$excluded; Stages=$comparison }
    }
}

function Show-CinemaSiteSummary($Summary) {
    $s=$Summary
    $f=$s.Features
    $rate=if ($s.Inventory) { "$($s.CoveragePercent)%" } else { '分母未知' }
    "【$($s.Name)】观察 $($s.Observed) 个位置，清单覆盖 $($s.Covered)/$($s.Inventory)（$rate），超时 $($s.TimeoutSites) 个，交互 $($s.InteractionSites) 个。"
    $avRate=if ($s.DecodeAttempted) { "（$($s.AVPercent)%）" } else { '' }
    "解码尝试 $($s.DecodeAttempted) 个，音视频 $($s.AV) 个$avRate，纯音频 $($s.AudioOnly) 个，未证实 $($s.DecodeUnverified) 个。"
    "观察中未尝试解码 $($s.DecodeNotAttempted) 个，含明确跳过 $($s.DecodeSkipped) 个。单独排除诊断 $($s.DiagnosticRows) 行。"
    "筛选返回 $([int]$f['FilterReply']) 个，列表变化 $([int]$f['FilterChanged']) 个，无可用筛选项 $([int]$f['NoFilter']) 个，搜索返回 $([int]$f['SearchReply']) 个，未提供搜索 $([int]$f['Skipsearch']) 个。"
    "菜单卡片样本 $($s.MenuCardSamples) 条，带动作 $([int]$f['Actions']) 站，宿主工具 $([int]$f['HostTool']) 个，仅目录 $([int]$f['NoSample']) 个，待核对脚本 $([int]$f['NeedsReview']) 个。"
    "收到展示内容 $([int]$f['Presentation']) 站，需要另发指令 $([int]$f['Command']) 站，尝试换线 $([int]$f['Retried']) 站，换线后解码达标 $([int]$f['Recovered']) 站。"
    if ($f['MissingSearch'] -or $f['EmptySearch'] -or $f['MissingPlayer'] -or $f['EmptyPlayer'] -or $f['GuardedPlayer']) {
        "未实现搜索 $([int]$f['MissingSearch']) 站，搜索空响应 $([int]$f['EmptySearch']) 站。未实现播放解析 $([int]$f['MissingPlayer']) 站，播放空响应 $([int]$f['EmptyPlayer']) 站，受保护线路空响应 $([int]$f['GuardedPlayer']) 站，复用原分集直链 $([int]$f['DirectEpisode']) 站。"
    }
    foreach ($notice in $s.Warnings) { "注意　$notice" }
    $s.Groups | Format-Table Input,Expected,ScenarioSites,Observed,ScenarioPercent,State,Inventory,Home,Category,Filter,Search,Detail,Resolve,AV,Audio,Menu,Tools,Review,Timeout,Interactions -AutoSize | Out-String -Width 230
    $s.Stages | Format-Table Stage,Attempted,Success,Percent,Unverified,Timeout,Interaction -AutoSize | Out-String -Width 150
    if ($s.Routes.Count) { $s.Routes | Format-Table -AutoSize | Out-String -Width 100 }
    if ($s.Failures.Count) {
        '原因按阶段和位置分别去重，同一位置可有多个原因。Unverified 只计实际尝试后未达标的位置，NotAttempted 单列未尝试的位置。'
        $s.Failures | Format-Table -AutoSize | Out-String -Width 120
    }
    if ($s.Followup.Count) {
        '建议补测，仓号从 1 开始，位置从 0 开始。'
        foreach ($task in ($s.Followup | Select-Object -First $Top)) {
            $positions=if ($task.Positions.Count) { '　位置 '+(($task.Positions | Select-Object -First 32) -join ',') } else { '' }
            if ($task.Positions.Count -gt 32) { $positions+=" 等 $($task.Positions.Count) 个，完整列表见 -AsObject" }
            "仓 $($task.Input)　$($task.Task)$positions"
        }
    }
}

$runs=@(for ($i=0;$i -lt $names.Count;$i++) {
    $sample=if ($SampleMs.Count -eq 1) { $SampleMs[0] } else { $SampleMs[$i] }
    Read-CinemaSiteBatch $names[$i] $sample
})
$result=[pscustomobject]@{ Batches=@($runs | ForEach-Object { Get-CinemaSiteSummary $_ }); Combined=$null; Retest=$null }
if ($runs.Count -gt 1 -and !$Separate) {
    $analysis=Merge-CinemaSiteBatches $runs
    $result.Combined=$analysis.Combined
    $result.Retest=$analysis.Retest
}
if ($AsObject) { $result; return }
if ($Json) { $result | ConvertTo-Json -Depth 10; return }
'各阶段按尝试过该阶段的不同位置计算。菜单只计发现，解析只计非分享网址。音视频须同一记录同时满足帧、音频缓冲和推进时长。'
foreach ($summary in $result.Batches) { Show-CinemaSiteSummary $summary }
if ($result.Combined) {
    '累计表使用首轮清单，同一位置在任一轮达到相应阶段要求即计一次。'
    Show-CinemaSiteSummary $result.Combined
    "复测与首轮重叠 $($result.Retest.Matched) 站，补充 $($result.Retest.Added) 站，排除 $($result.Retest.ExcludedObservations) 次无法对齐的观测。"
    '下表比较首轮和最后一次同阶段观测，改变探测条件的结果单列。'
    $result.Retest.Stages | Format-Table Stage,Paired,Improved,Regressed,StillPassed,StillUnverified,FirstAttempt,DifferentProbe -AutoSize | Out-String -Width 180
}

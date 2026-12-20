#requires -Version 7.4
<#
.SYNOPSIS
Exercises the offline report reader with synthetic, sanitized counters. No source list or adb.
#>
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Use-Workspace.ps1"
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1" -Force
Set-StrictMode -Version 3.0
$reader = Join-Path $PSScriptRoot 'Measure-AndroidSites.ps1'
$checks = 0
function Assert-CinemaMetric([bool]$Condition,[string]$Case) {
    if (!$Condition) { throw "站点统计回归失败，$Case" }
    $script:checks++
}
function Write-CinemaMetricFixture([string]$Name,[string[]]$Inventory,[hashtable]$Scenarios) {
    $folder = (New-Item -ItemType Directory -Path (Join-Path $fixtures $Name)).FullName
    if ($Inventory.Count) {
        Set-Content -LiteralPath (Join-Path $folder 'input-0.txt') -Encoding utf8 -Value $Inventory
    }
    foreach ($num in $Scenarios.Keys) {
        Set-Content -LiteralPath (Join-Path $folder "input-$num.txt") -Encoding utf8 -Value $Scenarios[$num]
    }
}
function Get-CinemaMetricStage($Summary,[string]$Code) {
    $selected = @($Summary.Stages | Where-Object Code -eq $Code)
    if ($selected.Count -ne 1) { throw "缺少唯一阶段 $Code" }
    $selected[0]
}
function Assert-CinemaMetricRejection([scriptblock]$Action,[string]$Case) {
    $rejected = $false
    try { $null = & $Action } catch { $rejected = $true }
    Assert-CinemaMetric $rejected $Case
}

$oldRoot = $env:TV_DATA_ROOT
$run = New-CinemaTestRun -Purpose 'site-metrics'
try {
    $env:TV_DATA_ROOT = (New-Item -ItemType Directory -Path (Join-Path $run.Path 'profile')).FullName
    $fixtures = (New-Item -ItemType Directory -Path (Join-Path $run.Path 'fixtures')).FullName
    $done = 'instrumentation=complete'
    $sample = 'sampleMs=1300 item=0 line=-1 recover=true decode=true'
    $video = 'decode=ok frames=6 audio=12 pos=1300 error=none failedHttp=0'
    $audio = 'decode=audio frames=0 audio=12 pos=1300 error=none failedHttp=0'
    $failed = 'decode=failed frames=0 audio=0 pos=0 error=ERROR_CODE_IO_BAD_HTTP_STATUS failedHttp=404'
    $digest = 'a' * 16
    $another = 'b' * 16
    $receipt = 'c' * 64
    $manifest = "input=1 manifest=$digest sites=7"
    $fixture = @(
        'repos=2 failed=1 raw=8'
        'input=1 all=7 direct=1 csp=2/4 scripts=2'
        $manifest
        'input=1 groups=2 unread=0 live=4 uz=3'
        'input=2 groups=1 unread=0 live=0 uz=0'
        'input=2 all=1 direct=1 csp=0/0 scripts=0'
        "input=2 manifest=$another sites=1"
        'input=3 groups=0 unread=1 live=0 uz=0'
        $done
    )
    Write-CinemaMetricFixture scope @() @{
        1=@($sample,'repos=1 failed=0 sites=1',"input=1 manifest=$digest sites=1",
            'input=1 position=0 phase=home error=UserProblem cause=scope-expired',$done)
    }
    $scope = (& $reader -ResultsRoot $fixtures -Batch scope -AsObject).Batches[0]
    Assert-CinemaMetric ('scope-expired' -in $scope.Failures.Cause -and 'network' -notin $scope.Failures.Cause) '旧组件回调与上游网络故障分列'
    Write-CinemaMetricFixture hints $fixture @{
        1=@($sample,'repos=2 failed=0 sites=7',$manifest,
            'input=1 position=0 phase=play error=Failure cause=uz-SNIFFUA-H0',
            'input=1 position=0 phase=play error=Failure cause=uz-PAGESCRIPT-H200',
            'input=1 position=0 phase=play error=Failure cause=uz-PAGEUNKNOWN-H200',
            'input=1 position=1 detailShape=1111111111111111',
            'input=1 position=1 playerShape=0101010101010101',
            'input=1 position=2 runtime=component settings=true',
            'input=1 position=3 playerShape=11111111111111111',
            'input=1 position=3 playerShape=1111111111111111 home=1',
            'input=1 position=3 runtime=script settings=false search=1',$done)
    }
    Set-Content -LiteralPath (Join-Path $fixtures 'hints/runtime-1.txt') -Encoding utf8 -Value @(
        $manifest,'input=1 position=4 runtime=uz settings=false','input=1 position=5 runtime=protocol settings=true')
    Set-Content -LiteralPath (Join-Path $fixtures 'hints/review-1.txt') -Encoding utf8 -Value @(
        'input=1 position=6 playerShape=1111111111111111')
    $hints = (& $reader -ResultsRoot $fixtures -Batch hints -Repository 1 -IncludePositions -AsObject).Batches[0]
    Assert-CinemaMetric ($hints.DiagnosticRows -eq 3 -and $hints.IgnoredRows -eq 3 -and
        $hints.Observed -eq 1 -and $hints.Covered -eq 1 -and $hints.Positions[0].Position -eq 0) '独立分类与核对文件、混排结构提示不计入操作覆盖'
    Assert-CinemaMetric ('uz-SNIFFUA-H0' -in $hints.Failures.Cause -and !$hints.DecodeAttempted -and
        !$hints.Groups[0].Resolve) '浏览器标识拒绝仅表示解析尝试，不能计作解析成功或尝试解码'
    Assert-CinemaMetric ('uz-PAGESCRIPT-H200' -in $hints.Failures.Cause -and
        'uz-PAGEUNKNOWN-H200' -notin $hints.Failures.Cause) '宿主只接受明确的静态页面分类，HTTP 成功不代表发现媒体'
    Write-CinemaMetricFixture mixed $fixture @{
        1=@(
            $sample
            'repos=2 failed=0 sites=7'
            $manifest
            'input=1 position=0 home=0 classes=1'
            'input=1 position=0 category=-1'
            'input=1 position=0 search=-1'
            'input=1 position=0 filter=none'
            'input=1 position=0 detail=1 lines=2 episodes=4'
            'input=1 position=0 line=0 resolved=true cloud=false media=false route=secure'
            "input=1 position=0 line=0 $video"
            "input=1 position=0 line=1 $audio"
            'input=1 position=1 search=0'
            'input=1 position=1 line=1 interaction=false'
            "input=1 position=1 line=1 $audio"
            'input=1 position=2 phase=home timeout'
            'input=1 position=2 phase=home timeout'
            "input=1 position=2 line=0 $($video.Replace('audio=12','audio=0'))"
            "input=1 position=2 line=1 $($video.Replace('frames=6','frames=0'))"
            'input=1 position=3 tool=Cloud'
            'input=1 position=4 review=script'
            'input=1 position=5 skip=foreground'
            'input=1 position=6 line=0 p=false jx=false targets=1 kind=media empty=false denied=false rules=1'
            'input=1 position=6 detailShape=0101010101010101'
            "input=1 position=6 receipt=$receipt bytes=221 methods=1011011 features=00001110 shape=010101010101010101010101"
            'input=1 position=6 inspection=timeout'
            'input=1 position=6 lines=9'
            'input=1 position=6 entries=4'
            'input=1 position=6 line=4 frames=9'
            'input=1 position=6 home=0 home=2'
            'input=1 position=6 menu=33'
            'input=1 position=6 detail=1 unexpected=fixturetext'
            $done
        )
        2=@($sample,'repos=1 failed=0 sites=1',"input=2 manifest=$another sites=1",'input=2 position=0 phase=decode timeout')
    }
    $summary = (& $reader -ResultsRoot $fixtures -Batch mixed -Repository 1 -IncludePositions -AsObject).Batches[0]
    $group = $summary.Groups[0]
    Assert-CinemaMetric ($summary.InventoryComplete -and $summary.Inventory -eq 7 -and $summary.Groups.Count -eq 1 -and
        $group.Groups -eq 2 -and $group.Live -eq 4 -and $group.Uz -eq 3) '按仓选择，分支行可晚于入口行'
    Assert-CinemaMetric ($summary.Observed -eq 6 -and $summary.Covered -eq 6 -and $summary.CoveragePercent -eq 85.7 -and
        $group.ScenarioPercent -eq 85.7 -and $summary.Uncovered -eq 1) '清单与场景分母'
    Assert-CinemaMetric ($summary.DiagnosticRows -eq 7 -and $summary.IgnoredRows -eq 3 -and
        $summary.Positions.Position -notcontains 6) '独立诊断行、重复字段、无效计数和未知字段都不能增加覆盖'
    Assert-CinemaMetric ($summary.DecodeAttempted -eq 3 -and $summary.AV -eq 1 -and $summary.AudioOnly -eq 1 -and
        $summary.DecodeUnverified -eq 1 -and $summary.DecodeNotAttempted -eq 3 -and $summary.DecodePercent -eq 66.7) '同一条解码证据与音频互斥'
    $skip = $summary.Failures | Where-Object Cause -eq 'skip-foreground'
    Assert-CinemaMetric ($skip.NotAttempted -eq 1 -and $skip.Unverified -eq 0 -and $summary.DecodeSkipped -eq 1 -and
        $group.DecodeSucceeded -eq 2 -and $group.DecodeUnverified -eq 1) '跳过不是一次解码失败'
    Assert-CinemaMetric ((Get-CinemaMetricStage $summary Home).Success -eq 1 -and
        (Get-CinemaMetricStage $summary Recommendations).Success -eq 0 -and
        (Get-CinemaMetricStage $summary Recommendations).Timeout -eq 1 -and $summary.TimeoutSites -eq 1) '首页和推荐卡片分开，重复超时只计一次'
    Assert-CinemaMetric ((Get-CinemaMetricStage $summary Search).Attempted -eq 1 -and
        (Get-CinemaMetricStage $summary Category).Attempted -eq 0 -and
        (Get-CinemaMetricStage $summary Filter).Attempted -eq 0 -and $summary.InteractionSites -eq 1 -and
        $group.Tools -eq 1 -and $group.Review -eq 1) '空命中、无能力、交互、工具和待审核分别计数'
    $subset = (& $reader -ResultsRoot $fixtures -Batch mixed -Repository 1,3,12 -AsObject).Batches[0]
    Assert-CinemaMetric (!$subset.InventoryComplete -and $subset.FailedRepositories -eq 1 -and
        $subset.UnlistedRepositories -eq 1 -and $subset.Inventory -eq 7 -and $subset.Observed -eq 6) '已知失败和未列出输入分别报告'
    $json = & $reader -ResultsRoot $fixtures -Batch mixed -IncludePositions -Json
    $all = ($json | ConvertFrom-Json -Depth 10).Batches[0]
    Assert-CinemaMetric ($json -notmatch "$receipt|$digest|$another|fixturetext" -and $all.Inventory -eq 8 -and
        $all.Groups[1].State -eq 'partial' -and $all.Covered -eq 7) '不输出摘要和额外字段，保留部分观测'
    Assert-CinemaMetric ((& $reader -ResultsRoot $fixtures -Batch mixed -Top 2 | Out-String).Contains('诊断 7 行')) '终端文本输出'
    Assert-CinemaMetricRejection { & $reader -ResultsRoot $fixtures -Batch mixed -Repository 1,1 } '重复输入'
    Assert-CinemaMetricRejection { & $reader -ResultsRoot $fixtures -Batch mixed,mixed } '重复批次'

    $shape = 'input=1 all=3 direct=1 csp=1/2 scripts=0'
    $header = 'repos=1 failed=0 raw=3'
    $scenario = 'repos=1 failed=0 sites=3'
    $manifest = "input=1 manifest=$digest sites=3"
    $branch = 'input=1 groups=1 unread=0 live=0 uz=0'
    $inventory = @($header,$branch,$manifest,$shape,$done)
    $prefix = @($sample,$scenario,$manifest)
    Write-CinemaMetricFixture baseline $inventory @{1=$prefix+@(
        'input=1 position=0 home=1 classes=0'
        'input=1 position=0 search=0'
        "input=1 position=0 line=0 $video"
        "input=1 position=1 line=0 $failed"
        $done
    )}
    Write-CinemaMetricFixture next $inventory @{1=$prefix+@(
        'input=1 position=0 home=0 classes=0'
        'input=1 position=0 search=1'
        'input=1 position=0 phase=decode timeout'
        'input=1 position=1 retryFrom=0 to=1'
        "input=1 position=1 line=1 $video"
        "input=1 position=2 line=0 $audio"
        $done
    )}
    $pair = & $reader -ResultsRoot $fixtures -Batch baseline,next -AsObject
    $change = Get-CinemaMetricStage $pair.Retest Decode
    Assert-CinemaMetric ($pair.Retest.Matched -eq 2 -and $pair.Retest.Added -eq 1 -and $change.Paired -eq 2 -and
        $change.Improved -eq 1 -and $change.Regressed -eq 1 -and $change.FirstAttempt -eq 1) '首轮与复测按最后尝试配对'
    Assert-CinemaMetric ($pair.Combined.Observed -eq 3 -and $pair.Combined.DecodeSucceeded -eq 3 -and
        $pair.Combined.AV -eq 2 -and $pair.Combined.AudioOnly -eq 1 -and $pair.Combined.Features.Recovered -eq 1 -and
        ($pair.Combined.Failures | Where-Object Cause -eq 'http-404').Unverified -eq 0) '累计成功不冲掉失败证据'
    Write-CinemaMetricFixture duration $inventory @{1=@($sample.Replace('1300','8000'),$scenario,$manifest,
        "input=1 position=0 line=0 $video",$done)}
    $changed = & $reader -ResultsRoot $fixtures -Batch baseline,next,duration -AsObject
    Assert-CinemaMetric ((Get-CinemaMetricStage $changed.Retest Decode).DifferentProbe -eq 1 -and
        $changed.Combined.Groups[0].SampleSource -eq 'mixed' -and $null -eq $changed.Combined.Groups[0].SampleMs -and
        (Get-CinemaMetricStage $changed.Retest Search).Improved -eq 1) '变更时长只影响解码比较'
    $separate = & $reader -ResultsRoot $fixtures -Batch baseline,next -Separate -AsObject
    Assert-CinemaMetric (!$separate.Combined -and !$separate.Retest -and $separate.Batches.Count -eq 2) '仅展示各批次'

    Write-CinemaMetricFixture legacy @($header,$shape,$done) @{1=@($scenario,
        "input=1 position=0 $($video.Replace('1300','1200'))"
        "input=1 position=1 $($audio.Replace('1300','1200'))"
        "input=1 position=2 $($video.Replace(' failedHttp=0',''))"
        $done
    )}
    $prior = & $reader -ResultsRoot $fixtures -Batch baseline,legacy -SampleMs 1300,1150 -AsObject
    $legacy = $prior.Batches[1]
    Assert-CinemaMetric ($legacy.Groups[0].Inventory -eq 'position-only' -and $null -eq $legacy.Groups[0].ScenarioPercent -and
        $legacy.Covered -eq 3 -and $legacy.AV -eq 1 -and $legacy.AudioOnly -eq 0 -and $legacy.DecodeUnverified -eq 2 -and
        $null -eq $prior.Combined.Groups[0].ScenarioPercent) '旧报告按参数核验，缺顺序摘要不声称场景已核对'
    Write-CinemaMetricFixture changed $inventory @{1=@($sample,$scenario,$manifest.Replace($digest,$another),
        'input=1 position=2 home=1',$done)}
    Write-CinemaMetricFixture branch @($header,$branch.Replace('groups=1','groups=2'),$manifest,$shape,$done) @{
        1=@($sample,$scenario.Replace('repos=1','repos=2'),$manifest,'input=1 position=2 home=1',$done)
    }
    Write-CinemaMetricFixture conflict $inventory @{1=@($sample,$scenario,$manifest.Replace('sites=3','sites=2'),
        $manifest,'input=1 position=0 home=1',$done)}
    $conflict = & $reader -ResultsRoot $fixtures -Batch baseline,changed,branch,conflict -AsObject
    Assert-CinemaMetric ($conflict.Batches[1].Groups[0].ScenarioPercent -eq 33.3 -and
        $conflict.Batches[1].Observed -eq 1 -and $conflict.Batches[1].Covered -eq 0 -and
        $conflict.Batches[1].Unmatched -eq 1 -and $null -eq $conflict.Batches[3].Groups[0].ScenarioPercent) '清单变化与场景自身冲突分开'
    Assert-CinemaMetric ($conflict.Batches[2].Covered -eq 1 -and $conflict.Combined.Covered -eq 2 -and
        $conflict.Retest.ExcludedObservations -eq 3) '同数重排、分支变化、重复清单计数冲突不得合并'
    Write-CinemaMetricFixture denied $inventory @{1=@($sample.Replace('decode=true','decode=false'),
        $scenario,$manifest,"input=1 position=1 $video",'input=1 position=2 retryFrom=0 to=1',$done)}
    $disabled = (& $reader -ResultsRoot $fixtures -Batch denied -AsObject).Batches[0]
    Assert-CinemaMetric ($disabled.DecodeAttempted -eq 0 -and $disabled.Observed -eq 0 -and
        !$disabled.Groups[0].ScenarioVerified -and $null -eq $disabled.DecodePercent) '关闭解码时拒绝矛盾的播放回执'
    Write-CinemaMetricFixture document $inventory @{1=$prefix+@(
        "input=1 position=0 $video document=PAGE followed=false"
        "input=1 position=1 $video document=PAGE followed=true"
        "input=1 position=2 $video document=LOGIN followed=false"
        $done
    )}
    $docs = (& $reader -ResultsRoot $fixtures -Batch document -AsObject).Batches[0]
    Assert-CinemaMetric ($docs.DecodeSucceeded -eq 1 -and $docs.DecodeUnverified -eq 2 -and
        $docs.Failures.Cause -contains 'document-login') '文档与授权拦截不能计解码成功'
    Write-CinemaMetricFixture broken @($header,$header,$shape,$manifest,$done) @{1=$prefix+@('input=1 position=2 home=1',$done)}
    $broken = & $reader -ResultsRoot $fixtures -Batch baseline,broken -Repository 1 -AsObject
    Assert-CinemaMetric (!$broken.Batches[1].InventoryComplete -and $broken.Retest.ExcludedObservations -eq 1) '筛选不能令矛盾的初始合计变为可合并'
    Write-CinemaMetricFixture missing @() @{}
    $missing = (& $reader -ResultsRoot $fixtures -Batch missing -AsObject).Batches[0]
    Assert-CinemaMetric (!$missing.InventoryComplete -and !$missing.Observed -and $null -eq $missing.CoveragePercent) '全缺报告不能虚构分母'
    Write-CinemaMetricFixture standalone @() @{1=$prefix+@('input=1 position=2 home=1',$done)}
    $standalone = (& $reader -ResultsRoot $fixtures -Batch standalone -Repository 1 -AsObject).Batches[0]
    Assert-CinemaMetric ($standalone.Observed -eq 1 -and !$standalone.Covered -and $null -eq $standalone.CoveragePercent -and
        $standalone.Groups[0].ScenarioPercent -eq 33.3 -and $standalone.Groups[0].Inventory -eq 'no-inventory') '仅场景可以报告自身进度'
    Write-CinemaMetricFixture split @($header,$shape,$manifest,$branch.Replace('unread=0','unread=1'),$done) @{
        1=@($sample,$scenario.Replace('failed=0','failed=1'),$manifest,'input=1 position=0 search=1',$done)
    }
    $split = (& $reader -ResultsRoot $fixtures -Batch split -AsObject).Batches[0]
    Assert-CinemaMetric (!$split.InventoryComplete -and $split.Covered -eq 1 -and $split.Groups[0].Unread -eq 1 -and
        $split.Groups[0].ScenarioVerified) '未读取分支即使场景一致也不能声称完整清单'
    Write-CinemaMetricFixture joined $inventory @{1=@($sample.Replace('1300','8000'),$sample,$scenario,$manifest,
        "input=1 position=0 $video",$done)}
    $joined = (& $reader -ResultsRoot $fixtures -Batch joined -AsObject).Batches[0]
    Assert-CinemaMetric ($joined.Groups[0].State -eq 'conflict' -and !$joined.DecodeSucceeded -and !$joined.Covered -and
        $null -eq $joined.Groups[0].SampleMs) '拼接多个时长的报告不选较短条件'
    Write-CinemaMetricFixture incompatible $inventory @{1=$prefix+@(
        'input=1 position=0 phase=home timeout home=1'
        'input=1 position=1 phase=play interaction=true resolved=true cloud=false'
        'input=1 position=2 detail=1 lines=0 episodes=0'
        $done
    )}
    $invalid = (& $reader -ResultsRoot $fixtures -Batch incompatible -AsObject).Batches[0]
    Assert-CinemaMetric ($invalid.Observed -eq 1 -and $invalid.IgnoredRows -eq 2 -and !$invalid.Groups[0].Home -and
        !$invalid.Groups[0].Resolve -and (Get-CinemaMetricStage $invalid Lines).Unverified -eq 1) '相互矛盾的状态不能成为成功证据'
    $excluded = & $reader -ResultsRoot $fixtures -Batch changed,branch -AsObject
    Assert-CinemaMetric ($excluded.Combined.Groups[0].State -eq 'excluded' -and
        $null -eq $excluded.Combined.Groups[0].ScenarioPercent) '剔除的首轮场景不会生成累计场景比例'
    Write-CinemaMetricFixture deferred $inventory @{1=$prefix+@(
        'input=1 position=0 review=script'
        'input=1 position=1 skip=metered'
        'input=1 position=2 catalog-only'
        $done
    )}
    $recovered = & $reader -ResultsRoot $fixtures -Batch deferred,next -AsObject
    Assert-CinemaMetric (!$recovered.Combined.DecodeSkipped -and !$recovered.Combined.Groups[0].Review -and
        !$recovered.Combined.Groups[0].CatalogOnly -and $recovered.Combined.Features.ReviewObserved -eq 1 -and
        $recovered.Combined.Features.CatalogOnlyObserved -eq 1 -and
        !@($recovered.Combined.Followup | Where-Object Task -Match '非计费|尚未执行').Count) '实际补测后保留历史证据，不重复列为尚未尝试'
    Write-CinemaMetricFixture directory $inventory @{1=$prefix+@(
        'input=1 position=0 phase=home error=DirectoryReadProblem cause=dir-pipe-empty'
        'input=1 position=1 phase=home error=DirectoryReadProblem cause=dir-native-abi'
        'input=1 position=2 phase=home error=DirectoryReadProblem cause=dir-init-interrupted'
        'input=1 position=2 phase=search error=DirectoryReadProblem cause=dir-unknown-payload'
        $done
    )}
    $dir = (& $reader -ResultsRoot $fixtures -Batch directory -AsObject).Batches[0]
    $homeFailures = @($dir.Failures | Where-Object Stage -eq 'Home')
    Assert-CinemaMetric (@($homeFailures | Where-Object Cause -eq 'dir-pipe-empty').Count -eq 1 -and
        @($homeFailures | Where-Object Cause -eq 'dir-native-abi').Count -eq 1) '空管道和实际指令集冲突分开记录'
    Assert-CinemaMetric (@($homeFailures | Where-Object Cause -eq 'dir-init-interrupted').Count -eq 1) '初始化时进程中断单独统计'
    Assert-CinemaMetric (!@($dir.Failures | Where-Object Cause -eq 'dir-unknown-payload').Count) '诊断码仅保留已知枚举'
    Write-Output "站点统计脱敏回归通过 $checks 项。"
} finally {
    $env:TV_DATA_ROOT = $oldRoot
    Close-CinemaTestRun -Run $run
}

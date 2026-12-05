[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$PackDirectory,
    [Parameter(Mandatory)][string]$ReferenceDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(2,60)][int]$RequestTimeoutSeconds = 30,
    [string]$SearchTerm = '三体'
)
$ErrorActionPreference='Stop'
Set-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
$app=(Resolve-Path -LiteralPath $AppDirectory).Path
$packs=(Resolve-Path -LiteralPath $PackDirectory).Path
$references=(Resolve-Path -LiteralPath $ReferenceDirectory).Path
$output=(New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
if (Test-Path -LiteralPath (Join-Path $output 'sweep-result.json')) { throw 'Use a fresh output directory for each source snapshot.' }
$repositories=@(
    @{Name='肥猫';Id='feimao';Pack='feimao-desktop'},
    @{Name='摸鱼';Id='moyu';Pack='moyu-desktop'},
    @{Name='潇洒';Id='xiaosa';Pack='xiaosa-desktop'},
    @{Name='小虎斑';Id='xiaohuban';Pack='xiaohuban-desktop'},
    @{Name='饭太硬';Id='fantaitang';Pack='fantaitang'},
    @{Name='嗷呜';Id='aowu';Pack='aowu-desktop'},
    @{Name='王二小';Id='wangerxiao';Pack='wangerxiao-desktop'}
)
$results=@()
$inputRoot=(New-Item -ItemType Directory -Force -Path (Join-Path $output 'inputs')).FullName
$inputPacks=(New-Item -ItemType Directory -Force -Path (Join-Path $inputRoot 'packs')).FullName
$inputReferences=(New-Item -ItemType Directory -Force -Path (Join-Path $inputRoot 'references')).FullName
$inputs=@()
foreach ($repository in $repositories) {
    $packFiles=@(Get-ChildItem -LiteralPath $packs -File -Filter ($repository.Pack+'-v*.zip'))
    if ($packFiles.Count -ne 1) { throw ('Expected exactly one candidate pack for '+$repository.Id) }
    $target=(New-Item -ItemType Directory -Force -Path (Join-Path $inputReferences $repository.Name)).FullName
    $reference=Join-Path $references ($repository.Name+'/本地包.zip')
    Copy-Item -LiteralPath $reference -Destination (Join-Path $target '本地包.zip')
    Copy-Item -LiteralPath $packFiles[0].FullName -Destination (Join-Path $inputPacks $packFiles[0].Name)
    $inputs+=@{repository=$repository.Id;referenceSha256=(Get-FileHash -LiteralPath $reference).Hash;packSha256=(Get-FileHash -LiteralPath $packFiles[0].FullName).Hash}
}
@{appSha256=(Get-FileHash -LiteralPath (Join-Path $app 'TV.dll')).Hash;engineSha256=(Get-FileHash -LiteralPath (Join-Path $app 'runtime/catvod-engine.jar')).Hash;inputs=$inputs;decoded=$false} |
    ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'sweep-inputs.json') -Encoding UTF8
$packs=$inputPacks
$references=$inputReferences
foreach ($repository in $repositories) {
    $packFiles=@(Get-ChildItem -LiteralPath $packs -File -Filter ($repository.Pack+'-v*.zip'))
    if ($packFiles.Count -ne 1) { throw ('Expected exactly one candidate pack for '+$repository.Id) }
    $report=Join-Path $output $repository.Id
    New-Item -ItemType Directory -Force -Path $report | Out-Null
    Write-Output ('START '+$repository.Id)
    $arguments=@('-NoProfile','-File',(Join-Path $PSScriptRoot 'run-site-probe.ps1'),
        '-AppDirectory',$app,'-RepoPack',$packFiles[0].FullName,'-OutputDirectory',$report,
        '-LocalRepository',(Join-Path $references ($repository.Name+'/本地包.zip')),
        '-RepositoryId',$repository.Id,'-RepositoryName',$repository.Name,'-AllowExternal',
        '-SearchTerm',$SearchTerm,'-RequestTimeoutSeconds',[string]$RequestTimeoutSeconds,'-AllLines')
    & (Join-Path $PSHOME 'pwsh.exe') @arguments *> (Join-Path $report 'driver.log')
    $probeCode=$LASTEXITCODE
    $records=@()
    $parseErrors=0
    $recordPath=Join-Path $report 'probe.jsonl'
    if (Test-Path -LiteralPath $recordPath) {
        foreach ($line in Get-Content -LiteralPath $recordPath) {
            if ($line.Trim()) { try {$records+=($line | ConvertFrom-Json)} catch {$parseErrors++} }
        }
    }
    $expected=0
    $stderr=Join-Path $report 'probe.stderr'
    if (Test-Path -LiteralPath $stderr) {
        $counts=[regex]::Match((Get-Content -LiteralPath $stderr -Raw),'Config[^\r\n]*: (\d+) sites, (\d+) live sources')
        if ($counts.Success) {$expected=[int]$counts.Groups[1].Value+[int]$counts.Groups[2].Value}
    }
    if ($parseErrors -gt 0 -or $expected -eq 0 -or $records.Count -ne $expected) {$probeCode=1}
    $results+=@{ repository=$repository.Id; exitCode=$probeCode; rows=$records.Count; expected=$expected; parseErrors=$parseErrors; decoded=$false; report=$recordPath }
    ConvertTo-Json -InputObject @($results) -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'sweep-progress.json') -Encoding UTF8
    Write-Output ('FINISHED '+$repository.Id+' exit='+$probeCode+' rows='+$records.Count)
}
ConvertTo-Json -InputObject @($results) -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'sweep-result.json') -Encoding UTF8
if (@($results | Where-Object {$_.exitCode -ne 0}).Count -gt 0) { exit 1 }

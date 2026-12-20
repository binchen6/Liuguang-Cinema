#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$AppDirectory = "$PSScriptRoot/../src/TV/bin/x64/Release/net10.0-windows10.0.19041.0/win-x64",
    [string]$Media = "$PSScriptRoot/../Android/qa-private/fixtures/media/cinema.mp4",
    [ValidateRange(1,10)][int]$Rounds = 1,
    [ValidateSet('sequential','stable','aggressive')][string[]]$Modes = @('sequential','stable','aggressive')
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Use-Workspace.ps1"
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1"
$root = Split-Path -Parent $PSScriptRoot
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$sample = (Resolve-Path -LiteralPath $Media).Path
$sampleHash = '08A208C4801352399395E16B4E3FB0C09F6DC3E746A4BD4BB1F90EEAB76EB8AE'
if ((Get-FileHash -LiteralPath $sample -Algorithm SHA256).Hash -ne $sampleHash) {
    throw 'Expected the shared synthetic 115-second cinema.mp4. Do not supply private media.'
}
$binaryHash = (Get-FileHash -LiteralPath "$app/TV.dll" -Algorithm SHA256).Hash
$dotnet = (Resolve-Path -LiteralPath "$root/.dotnet/dotnet.exe").Path
$sdk = & $dotnet --version
$ref = Get-ChildItem "$root/.dotnet/packs/Microsoft.NETCore.App.Ref" -Directory |
    Where-Object { Test-Path -LiteralPath "$($_.FullName)/ref/net10.0" } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$references = Get-ChildItem (Join-Path $ref.FullName 'ref/net10.0') -Filter '*.dll' | ForEach-Object { '/reference:"{0}"' -f $_.FullName }
$run = New-CinemaTestRun -Purpose webdav-playback
$oldRoot = $env:TV_DATA_ROOT
try {
    $testBuild = Join-Path $run.Path 'TV.ReleaseRegression.dll'
    $responseFile = Join-Path $run.Path 'compiler.rsp'
    @('/nologo','/target:exe','/nullable:enable','/langversion:latest',('/out:"{0}"' -f $testBuild),
        ('/reference:"{0}/TV.dll"' -f $app),('/reference:"{0}/LibVLCSharp.dll"' -f $app),('/reference:"{0}/CommunityToolkit.Mvvm.dll"' -f $app)) +
        $references + ('"{0}/webdav-playback-probe.cs"' -f $PSScriptRoot) + ('"{0}/playback-stability-regressions.cs"' -f $PSScriptRoot) |
        Set-Content -LiteralPath $responseFile -Encoding utf8
    & "$PSScriptRoot/Build-RegressionTool.ps1" -Tool webdav-playback -Dotnet $dotnet -Compiler "$root/.dotnet/sdk/$sdk/Roslyn/bincore/csc.dll" -ResponseFile $responseFile -OutputFile $testBuild
    '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.AspNetCore.App","version":"10.0.0"}}}' |
        Set-Content -LiteralPath "$($run.Path)/TV.ReleaseRegression.runtimeconfig.json" -Encoding utf8
    $report = Join-Path $root ('artifacts/qa-webdav-playback/' + [guid]::NewGuid().ToString('N') + '.jsonl')
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $report))
    Write-Host "Report: $report"
    $failures = 0
    $completed = 0
    for ($round = 0; $round -lt $Rounds; $round++) {
        for ($i = 0; $i -lt $Modes.Count; $i++) {
            $mode = $Modes[($i + $round) % $Modes.Count].ToLowerInvariant()
            $env:TV_DATA_ROOT = Join-Path $run.Path "profile-$round-$i"
            $result = Join-Path $run.Path "measurement-$round-$i.json"
            & $dotnet $testBuild $app $sample $binaryHash $sampleHash $mode ($round + 1) $result
            if ($LASTEXITCODE -ne 0) { $failures++ }
            if (Test-Path -LiteralPath $result) {
                $line = Get-Content -LiteralPath $result -Raw
                Write-Host $line
                Add-Content -LiteralPath $report -Value $line -Encoding utf8
                $measurement = $line | ConvertFrom-Json
                if ($measurement.Passed -and $measurement.Mode -eq $mode -and $measurement.Round -eq ($round + 1) -and
                    $measurement.Build -eq $binaryHash.Substring(0,16) -and $measurement.Active -eq 0 -and
                    $measurement.ReleasedCode -eq 404 -and $measurement.ContiguousBeforeSeek -le $measurement.SourceBytesBeforeSeek) {
                    $completed++
                }
            } elseif ($LASTEXITCODE -eq 0) { throw 'No WebDAV measurement was written.' }
        }
    }
    if ($failures -or $completed -ne $Rounds * $Modes.Count) {
        throw "Verified $completed of $($Rounds * $Modes.Count) WebDAV measurements. Inspect the per-run report."
    }
} finally {
    $env:TV_DATA_ROOT = $oldRoot
    Close-CinemaTestRun -Run $run
}
Write-Host "$completed WebDAV playback measurements verified. Isolated profiles removed."

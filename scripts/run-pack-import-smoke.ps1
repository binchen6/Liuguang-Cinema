param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$PackDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$app = (Get-Item -LiteralPath $AppDirectory).FullName
$packs = (Get-Item -LiteralPath $PackDirectory).FullName
$output = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$dotnet = Join-Path $root '.dotnet/dotnet.exe'
$sdk = & $dotnet --version
$ref = Get-ChildItem (Join-Path $root '.dotnet/packs/Microsoft.NETCore.App.Ref') -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$references = Get-ChildItem (Join-Path $ref.FullName 'ref/net10.0') -Filter '*.dll' | ForEach-Object { '/reference:"{0}"' -f $_.FullName }
$assembly = Join-Path $app ('TV.PackSmoke-' + [Guid]::NewGuid().ToString('N') + '.dll')
$response = Join-Path $output 'compile.rsp'
@('/nologo','/target:exe','/nullable:enable','/langversion:latest',('/out:"{0}"' -f $assembly),('/reference:"{0}/TV.dll"' -f $app)) + $references + ('"{0}/pack-import-smoke.cs"' -f $PSScriptRoot) | Set-Content -LiteralPath $response -Encoding UTF8
& $dotnet (Join-Path $root ".dotnet/sdk/$sdk/Roslyn/bincore/csc.dll") /noconfig "@$response"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
try { & $dotnet exec --runtimeconfig "$app/TV.runtimeconfig.json" --depsfile "$app/TV.deps.json" $assembly $packs $output; $code = $LASTEXITCODE }
finally { Remove-Item -LiteralPath $assembly }
exit $code

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^v\d+\.\d+\.\d+(?:-[0-9A-Za-z][0-9A-Za-z.-]*)?$')]
    [string]$Tag,
    [string]$Repository = 'binchen6/Liuguang-Cinema',
    [string]$Destination = (Join-Path $PSScriptRoot '../artifacts/installers'),
    [switch]$BaselineOnly
)

$ErrorActionPreference = 'Stop'
$releaseVersion = $Tag.Substring(1)
$version = $releaseVersion.Split('-', 2)[0]
if ($releaseVersion -ne $version -and !$PSBoundParameters.ContainsKey('Destination')) {
    $Destination = Join-Path $Destination $Tag
}
$releaseJson = gh release view $Tag --repo $Repository --json assets,body,isDraft
if ($LASTEXITCODE -ne 0) { throw "Could not read the assets for $Tag." }
$release = $releaseJson | ConvertFrom-Json
$assets = @($release.assets)
$fullNames = @("TV-$version-win-x64-portable.zip", "TV-Setup-$version-x64.exe")
$packages = @(foreach ($name in $fullNames) {
    $package = $assets | Where-Object Name -eq $name
    if (!$package) { throw "$Tag does not publish $name." }
    $package
})
if (!$BaselineOnly) {
    $pattern = '^TV-Update-{0}-from-\d+\.\d+\.\d+-x64\.exe$' -f [regex]::Escape($version)
    $incrementals = @($assets | Where-Object { $_.name -match $pattern })
    $notesPath = Join-Path $PSScriptRoot "../docs/releases/release-$releaseVersion.md"
    $remoteFull = $release.body -match '\[FORCE-FULL-UPDATE\]'
    $fullOnly = $remoteFull -or
        ((Test-Path -LiteralPath $notesPath) -and ((Get-Content -LiteralPath $notesPath -Raw) -match '\[FORCE-FULL-UPDATE\]'))
    if ($fullOnly) {
        if ($incrementals.Count) { throw "$Tag is full-only but has incremental packages." }
        # A local copy of the notes cannot tell an installed updater about the policy.
        # Apply the exact asset contract to drafts and to the release being built.
        # Older published archives and CI's baseline-only fetch retain their original contract.
        $properties = ([xml](Get-Content -LiteralPath "$PSScriptRoot/../Directory.Build.props" -Raw)).Project.PropertyGroup
        $current = [string]$properties.Version
        $suffix = $properties.SelectSingleNode('VersionSuffix')
        if ($suffix -and $suffix.InnerText) { $current += '-' + $suffix.InnerText }
        if ($release.isDraft -or $releaseVersion -eq $current) {
            if (!$remoteFull) { throw "$Tag is missing the remote full-update marker." }
            $expected = @($fullNames | ForEach-Object { $_; "$_.sha256" })
            if ($assets.Count -ne $expected.Count -or
                @($expected | Where-Object { $assets.name -cnotcontains $_ }).Count -or
                @($assets | Where-Object { $_.state -cne 'uploaded' -or $_.size -lt 1 }).Count) {
                throw "$Tag must contain exactly the four completed full-update assets."
            }
        }
    } else {
        if (!$incrementals.Count) { throw "$Tag does not publish any incremental package." }
        $packages += $incrementals
    }
}

$archive = (New-Item -ItemType Directory -Path $Destination -Force).FullName
foreach ($package in $packages) {
    $name = $package.name
    $checksumName = "$name.sha256"
    $checksumAsset = $assets | Where-Object Name -eq $checksumName
    if (-not $checksumAsset) { throw "$Tag does not publish $checksumName." }
    $staging = (New-Item -ItemType Directory -Path (Join-Path $archive ([guid]::NewGuid()))).FullName
    $archiveError = $null
    try {
        $checksum = Join-Path $archive $checksumName
        if (!(Test-Path -LiteralPath $checksum -PathType Leaf) -or !$checksumAsset.digest -or
            $checksumAsset.digest -ne "sha256:$((Get-FileHash -LiteralPath $checksum).Hash.ToLowerInvariant())") {
            gh release download $Tag --repo $Repository --dir $staging --pattern $checksumName
            if ($LASTEXITCODE -ne 0) { throw "Could not download $checksumName." }
            $checksum = Join-Path $staging $checksumName
        }
        if ($checksumAsset.digest -and $checksumAsset.digest -ne "sha256:$((Get-FileHash -LiteralPath $checksum).Hash.ToLowerInvariant())") {
            throw "SHA-256 mismatch for $checksumName."
        }
        $publishedHash = ((Get-Content -LiteralPath $checksum -Raw).Trim() -split '\s+', 2)[0]
        if ($publishedHash -notmatch '^[a-fA-F0-9]{64}$' -or
            ($package.digest -and $package.digest -ne "sha256:$publishedHash")) {
            throw "Invalid published SHA-256 for $name."
        }
        $file = Join-Path $archive $name
        if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-FileHash -LiteralPath $file).Hash -ne $publishedHash) {
            gh release download $Tag --repo $Repository --dir $staging --pattern $name
            if ($LASTEXITCODE -ne 0) { throw "Could not download $name." }
            $download = Join-Path $staging $name
            if ((Get-FileHash -LiteralPath $download).Hash -ne $publishedHash) { throw "SHA-256 mismatch for $name." }
            Move-Item -LiteralPath $download -Destination $file -Force
        }
        if ((Split-Path -Parent $checksum) -eq $staging) {
            Move-Item -LiteralPath $checksum -Destination (Join-Path $archive $checksumName) -Force
        }
        Write-Host "Archived and verified $file"
    } catch {
        $archiveError = $_.Exception.Message
        throw
    } finally {
        # A transient file handle can outlive the checksum check. Keep the original
        # failure visible if even the bounded cleanup retries cannot remove this run.
        for ($attempt=0; [IO.Directory]::Exists($staging); $attempt++) {
            try {
                if ([IO.Path]::GetDirectoryName($staging) -ne [IO.Path]::TrimEndingDirectorySeparator($archive) -or
                    (Get-Item -LiteralPath $staging -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw 'Unexpected archive staging directory.'
                }
                Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction Stop
                break
            } catch [IO.IOException] {
                if ($attempt -ge 2) {
                    if ($archiveError) { throw "$archiveError Cleanup failed: $($_.Exception.Message)" }
                    throw
                }
                Start-Sleep -Milliseconds 200
            }
        }
    }
}

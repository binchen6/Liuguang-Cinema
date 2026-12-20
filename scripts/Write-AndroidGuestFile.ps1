#requires -Version 7.2
# Deliver only test fixtures to the guest's private directory. A host UTF-8
# preamble can invalidate a URI even after the Android client trims whitespace.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^(?:emulator-[0-9]+|[a-zA-Z0-9_-]{4,64})$')][string]$Serial,
    [Parameter(Mandatory)][ValidateSet('cn.liuguang.cinema.debug','cn.liuguang.cinema.qa.debug','cn.liuguang.cinema.transportqa.debug')][string]$Package,
    [Parameter(Mandatory)][ValidateSet('pair.cast','invite.tmp','preferences-v2.txt','relay.mp4')][string]$Name,
    [Parameter(Mandatory)][byte[]]$Bytes
)
$ErrorActionPreference = 'Stop'
if ($Name -eq 'relay.mp4') {
    if ($Serial -cnotmatch '^emulator-55(80|82|84|86)$' -or $Package -ne 'cn.liuguang.cinema.qa.debug' -or
        $Bytes.Length -lt 512KB -or $Bytes.Length -gt 5MB -or [Text.Encoding]::ASCII.GetString($Bytes,4,4) -cne 'ftyp') {
        throw 'Relay media requires a disposable AVD and a bounded MP4 fixture.'
    }
} elseif ($Bytes.Length -lt 1 -or $Bytes.Length -gt 64KB) { throw 'Invalid guest fixture size.' }
$isEmulator = & adb -s $Serial shell getprop ro.kernel.qemu
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the device.' }
if ($Package -eq 'cn.liuguang.cinema.transportqa.debug') {
    $invite = [Text.Encoding]::UTF8.GetString($Bytes)
    $valid = $invite.StartsWith('liuguang://site/v1?host=&',[StringComparison]::Ordinal)
    if ($env:CINEMA_LINK_PHYSICAL -eq '1' -and $env:CINEMA_LINK_TEST_LAN -and
        $invite -cmatch '^liuguang://site/v1\?host=((?:10\.|172\.(?:1[6-9]|2[0-9]|3[01])\.|192\.168\.)[\d.]+)&' -and
        !$invite.Contains('&bt=') -and !$invite.Contains('&cable=')) {
        $local = [IPAddress]::Parse($Matches[1])
        $remote = [IPAddress]::Parse($env:CINEMA_LINK_TEST_LAN)
        $valid = $false
        foreach ($adapter in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
            if ($adapter.OperationalStatus -ne 'Up' -or $adapter.NetworkInterfaceType -notin 'Wireless80211','Ethernet','GigabitEthernet') { continue }
            foreach ($ip in $adapter.GetIPProperties().UnicastAddresses) {
                if (!$ip.Address.Equals($local) -or $ip.PrefixLength -notin 8..30 -or $remote.Equals($local)) { continue }
                $network = [byte[]](0..3 | ForEach-Object { $local.GetAddressBytes()[$_] -band $ip.IPv4Mask.GetAddressBytes()[$_] })
                $valid = [Net.IPNetwork]::new([IPAddress]::new($network),$ip.PrefixLength).Contains($remote)
            }
        }
    }
    if ($isEmulator -eq '1' -or $Name -ne 'invite.tmp' -or $Bytes.Length -notin 100..768 -or !$valid) {
        throw 'The dedicated guest requires an isolated radio, cable or verified same-subnet invite.'
    }
} elseif ($Serial -notmatch '^emulator-[0-9]+$' -or $isEmulator -cne '1') {
    throw 'Requires an isolated emulator.'
}

# This variable is local to the script. The payload never appears on a command
# line, in a clipboard, on shared storage or in the test report.
$OutputEncoding = [Text.UTF8Encoding]::new($false)
[Convert]::ToBase64String($Bytes) | & adb -s $Serial shell -T "run-as $Package sh -c 'umask 077; base64 -d > files/$Name'"
if ($LASTEXITCODE -ne 0) { throw 'Guest test file transfer failed.' }
$receipt = & adb -s $Serial shell "run-as $Package sha256sum files/$Name"
if ($LASTEXITCODE -ne 0 -or ($receipt -split '\s+')[0] -ne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes))) {
    throw 'Guest file differs from the source.'
}

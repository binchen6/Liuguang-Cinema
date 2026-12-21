#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Diagnostics.Process]$Process,
    [Parameter(Mandatory)][string]$Profile,
    [Parameter(Mandatory)][ValidateSet('Accept','Decline','Restore','RestorePending','WaitDisclaimer','ReadDisclaimer','DeclineAgreement','PlayDownload','ExitMain')]
    [string]$Decision
)

# Exercise the real dialogs only in a disposable process created by the caller.
# Neither the installed profile nor its read decisions are test fixtures.
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Profile))
$default = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'TV'
$assigned = $Process.StartInfo.Environment['TV_DATA_ROOT']
if ($Process.HasExited -or [IO.Path]::GetFileName($Process.StartInfo.FileName) -ine 'TV.exe' -or
    !$assigned -or [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($assigned)) -ine $root -or
    $root -notmatch '^[A-Za-z]:\\' -or $root -ieq $default -or
    $root.StartsWith($default + '\',[StringComparison]::OrdinalIgnoreCase) -or
    $default.StartsWith($root + '\',[StringComparison]::OrdinalIgnoreCase)) {
    throw 'Notice UI requires an isolated TV.exe launch.'
}
for ($dir = [IO.DirectoryInfo]::new($root); $dir; $dir = $dir.Parent) {
    if ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Notice UI profile must not traverse a link.'
    }
}
if ($root -notmatch '\\(?:[a-z][a-z0-9-]{0,30}-)?[a-f0-9]{32}(?:\\|$)' -and
    !(Test-Path -LiteralPath (Join-Path $root 'winui-qa.fixture') -PathType Leaf)) {
    throw 'Notice UI needs a unique run directory or a marked WinUI fixture.'
}
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
if (-not ('TV.NoticeUi.Win32Foreground' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace TV.NoticeUi {
    public static class Win32Foreground {
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int dwProcessId);
    }
}
'@
}
$pidFilter = [Windows.Automation.PropertyCondition]::new(
    [Windows.Automation.AutomationElement]::ProcessIdProperty,[int]$Process.Id)
$buttonFilter = [Windows.Automation.PropertyCondition]::new(
    [Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Button)
$log = Join-Path $root 'diagnostic.log'

function Read-NoticeTimes([string]$Title) {
    if (!(Test-Path -LiteralPath $log -PathType Leaf)) { return }
    $content = [string](Get-Content -LiteralPath $log -Encoding UTF8 -Raw -ErrorAction SilentlyContinue)
    foreach ($match in [regex]::Matches($content,"阅读$($Title)已完成，耗时 (\d+) ms")) {
        [long]$match.Groups[1].Value
    }
}

function Invoke-NoticeButton([string]$Name,[string]$Title,[switch]$ObserveOnly,[switch]$Immediate) {
    $deadline = [DateTime]::UtcNow.AddSeconds($(if ($Immediate) { 2 } else { 45 }))
    $disabled = $false
    $nextActivationUtc = [DateTime]::MinValue
    $lastButtonName = ''
    $lastForeground = $false
    $before = if ($Title) { @(Read-NoticeTimes $Title).Count } else { 0 }
    $clicked = $false
    do {
        if ($Process.HasExited) { throw "TV.exe exited while waiting for $Name." }
        if ($clicked) {
            $times = @(Read-NoticeTimes $Title)
            if ($times.Count -gt $before) {
                if ($times[-1] -lt 5000) { throw "$Title was confirmed too early." }
                Write-Verbose "$Title took $($times[-1]) ms."
                return
            }
        } else {
            try {
                $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll(
                    [Windows.Automation.TreeScope]::Children,$pidFilter)
                foreach ($window in $windows) {
                    $buttons = $window.FindAll([Windows.Automation.TreeScope]::Descendants,$buttonFilter)
                    foreach ($button in $buttons) {
                        $state = $button.Current
                        if ($state.ProcessId -ne $Process.Id -or $state.IsOffscreen -or
                            ($state.Name -cne $Name -and !$state.Name.StartsWith($Name + '（',[StringComparison]::Ordinal))) { continue }
                        $lastButtonName = $state.Name
                        if (!$state.IsEnabled) {
                            $hwnd = [IntPtr]$window.Current.NativeWindowHandle
                            $isForeground = $hwnd -ne [IntPtr]::Zero -and [TV.NoticeUi.Win32Foreground]::GetForegroundWindow() -eq $hwnd
                            $lastForeground = $isForeground
                            # A background test host can leave the newly created QA window
                            # inactive. Retry bringing that exact top-level window to the
                            # foreground without bypassing either five-second countdown.
                            if ($Title -and !$ObserveOnly -and !$isForeground -and
                                $window.Current.ProcessId -eq $Process.Id -and !$window.Current.IsOffscreen -and
                                [DateTime]::UtcNow -ge $nextActivationUtc) {
                                $nextActivationUtc = [DateTime]::UtcNow.AddMilliseconds(500)
                                try {
                                    [void][TV.NoticeUi.Win32Foreground]::AllowSetForegroundWindow($Process.Id)
                                    if ($hwnd -ne [IntPtr]::Zero) {
                                        [void][TV.NoticeUi.Win32Foreground]::ShowWindow($hwnd, 9)
                                        [void][TV.NoticeUi.Win32Foreground]::SetForegroundWindow($hwnd)
                                    }
                                    $window.SetFocus()
                                }
                                catch [InvalidOperationException] { Write-Verbose 'QA window does not accept direct keyboard focus.' }
                            }
                            $disabled = $true
                            if ($ObserveOnly) {
                                if (!$state.Name.StartsWith($Name + '（',[StringComparison]::Ordinal)) {
                                    throw "$Name was disabled without any countdown remaining."
                                }
                                return
                            }
                            continue
                        }
                        if ($Title -and !$disabled) { throw "$Name was never disabled during reading." }
                        if ($ObserveOnly) { throw "$Name was unexpectedly enabled." }
                        $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                        if (!$Title) { return }
                        $clicked = $true
                        break
                    }
                    if ($clicked) { break }
                }
            } catch [Windows.Automation.ElementNotAvailableException] {
                # A WinUI popup can be replaced during the transition.
            }
        }
        Start-Sleep -Milliseconds 110
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $Name (disabled=$disabled, invoked=$clicked, lastButton=$lastButtonName, foreground=$lastForeground)."
}

if ($Decision -eq 'ExitMain') {
    Invoke-NoticeButton '退出'
    return
}
if ($Decision -eq 'PlayDownload') {
    Invoke-NoticeButton '下载与本地媒体'
    $listFilter = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty,'OfflineMediaList')
    $rowFilter = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        if ($Process.HasExited) { throw 'The offline library closed early.' }
        try {
            $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll(
                [Windows.Automation.TreeScope]::Children,$pidFilter)
            foreach ($window in $windows) {
                $list = $window.FindFirst([Windows.Automation.TreeScope]::Descendants,$listFilter)
                if (!$list -or $list.Current.IsOffscreen) { continue }
                $items = $list.FindAll([Windows.Automation.TreeScope]::Descendants,$rowFilter)
                if ($items.Count -eq 0) { continue }
                if ($items.Count -ne 1 -or $items[0].Current.Name -cne '离线回归 · 已下载') {
                    throw 'Expected only the local download, without the duplicate or remote row.'
                }
                $items[0].GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
                Invoke-NoticeButton '播放'
                return
            }
        } catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 120
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The local download could not be selected.'
}
if ($Decision -in 'Restore','RestorePending') { Invoke-NoticeButton '设置 · 协议与联网' }
if ($Decision -ne 'DeclineAgreement') {
    Invoke-NoticeButton '已阅读，继续' '免责声明' -ObserveOnly:($Decision -eq 'WaitDisclaimer')
    if ($Decision -eq 'WaitDisclaimer') { return }
}
if ($Decision -in 'Decline','DeclineAgreement') {
    Invoke-NoticeButton '同意并继续' '用户协议' -ObserveOnly
    Invoke-NoticeButton '不同意，离线使用' -Immediate
} else {
    Invoke-NoticeButton '同意并继续' '用户协议' -ObserveOnly:($Decision -in 'ReadDisclaimer','RestorePending')
}

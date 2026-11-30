param(
    [string]$ReleaseExe = 'C:\Users\24580\WorkBuddy\2026-11-04-17-44-33\release\FileFlow.exe',
    [int]$TargetPid = 0,
    [switch]$SkipState
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class M32
{
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    public static IntPtr FindTopLevel(uint pid, string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p != pid) return true;
            if (!IsWindowVisible(h)) return true;
            var sb = new StringBuilder(512);
            GetWindowTextW(h, sb, sb.Capacity);
            if (sb.ToString() != title) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }
}
'@

function Find-ById($root, [string]$id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Find-Text($root, [string]$name) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Text)
    $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
    foreach ($e in $all) { if ($e.Current.Name -eq $name) { return $e } }
    return $null
}

function Invoke-El($el) {
    $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

$temp = $env:TEMP
$dir = Join-Path $temp 'ff_multi_e2e'
New-Item -ItemType Directory -Path $dir -Force | Out-Null
Set-Content -Path (Join-Path $dir 'a.txt') -Value 'a' -Encoding UTF8
Set-Content -Path (Join-Path $dir 'b.txt') -Value 'b' -Encoding UTF8
Remove-Item (Join-Path $dir 'result.txt') -ErrorAction SilentlyContinue

$hostPath = Join-Path $temp 'ff_multi_e2e_host.ps1'
$hostCode = @'
Add-Type -AssemblyName System.Windows.Forms
$dir = Join-Path $env:TEMP 'ff_multi_e2e'
$dlg = New-Object System.Windows.Forms.OpenFileDialog
$dlg.Multiselect = $true
$dlg.InitialDirectory = $dir
$dlg.Title = 'FF Multi Probe'
$r = $dlg.ShowDialog()
$out = if ($r -eq [System.Windows.Forms.DialogResult]::OK) { 'OK|' + ($dlg.FileNames -join '|') } else { "Cancel|$r" }
[IO.File]::WriteAllText((Join-Path $dir 'result.txt'), $out, (New-Object System.Text.UTF8Encoding($false)))
'@
[IO.File]::WriteAllText($hostPath, $hostCode, (New-Object System.Text.UTF8Encoding($false)))

$statePath = Join-Path $env:APPDATA 'FileFlow\state.json'
$managed = ($TargetPid -le 0 -and -not $SkipState)
$backup = if ($managed) { [IO.File]::ReadAllText($statePath, [Text.Encoding]::UTF8) } else { $null }
$utf8 = New-Object System.Text.UTF8Encoding($false)
$ff = $null
$hostProc = $null
$exitCode = 1
try {
    if ($managed) {
        $obj = $backup | ConvertFrom-Json
        $obj | Add-Member -NotePropertyName TakeoverDialogs -NotePropertyValue $true -Force
        [IO.File]::WriteAllText($statePath, ($obj | ConvertTo-Json -Depth 30), $utf8)

        Get-Process FileFlow -ErrorAction SilentlyContinue | Stop-Process -Force
        $ff = Start-Process -FilePath $ReleaseExe -PassThru
        $deadline = (Get-Date).AddSeconds(25)
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 300
            $ff.Refresh()
            if ($ff.MainWindowHandle -ne [IntPtr]::Zero) { break }
        }
        "FileFlow pid=$($ff.Id)"
    }
    else {
        $ff = Get-Process -Id $TargetPid -ErrorAction Stop
        "FileFlow pid=$($ff.Id) (reused)"
    }

    $hostProc = Start-Process -FilePath 'powershell.exe' -PassThru -ArgumentList @(
        '-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-File', $hostPath)

    $picker = [IntPtr]::Zero
    $deadline = (Get-Date).AddSeconds(25)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 300
        $picker = [M32]::FindTopLevel([uint32]$ff.Id, 'FF Multi Probe')
        if ($picker -ne [IntPtr]::Zero) { break }
    }
    "picker=$picker"
    if ($picker -eq [IntPtr]::Zero) { throw 'picker not found' }

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($picker)
    $list = Find-ById $root 'FileList'
    "list=$($list -ne $null)"
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline) {
        $ta = Find-Text $root 'a.txt'
        $tb = Find-Text $root 'b.txt'
        if ($ta -and $tb) { break }
        Start-Sleep -Milliseconds 300
    }
    "textA=$($ta -ne $null) textB=$($tb -ne $null)"

    if ($list) {
        $pat = ($list.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }) -join ', '
        "list-patterns=$pat"
    }
    if ($ta) {
        $patA = ($ta.GetSupportedPatterns() | ForEach-Object { $_.ProgrammaticName }) -join ', '
        "textA-patterns=$patA"
    }

    $selected = 0
    if ($ta) {
        try {
            $sa = $ta.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
            $sa.AddToSelection()
            $selected++
            'selected a via text pattern'
        } catch { 'textA selection pattern unavailable' }
    }
    if ($tb) {
        try {
            $sb = $tb.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
            $sb.AddToSelection()
            $selected++
            'selected b via text pattern'
        } catch { 'textB selection pattern unavailable' }
    }

    if ($selected -lt 2 -and $list) {
        try {
            $icp = $list.GetCurrentPattern([System.Windows.Automation.ItemContainerPattern]::Pattern)
            $ia = $icp.FindItemByProperty($null, [System.Windows.Automation.AutomationElement]::NameProperty, 'a.txt')
            $ib = $icp.FindItemByProperty($null, [System.Windows.Automation.AutomationElement]::NameProperty, 'b.txt')
            "containers a=$($ia -ne $null) b=$($ib -ne $null)"
            if ($ia) {
                $ia.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).AddToSelection()
                $selected++
            }
            if ($ib) {
                $ib.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).AddToSelection()
                $selected++
            }
        } catch { 'item container pattern unavailable' }
    }
    "selected=$selected"

    $nameBox = Find-ById $root 'FileNameBox'
    if ($nameBox) {
        $vp = $nameBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        "nameBox=$($vp.Current.Value)"
        if ($selected -lt 2) {
            $quoted = '"' + (Join-Path $dir 'a.txt') + '" "' + (Join-Path $dir 'b.txt') + '"'
            $vp.SetValue($quoted)
            "nameBox set to quoted absolute paths"
        }
    }

    $confirm = Find-ById $root 'ConfirmBtn'
    Invoke-El $confirm
    'confirm invoked'

    $resPath = Join-Path $dir 'result.txt'
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $resPath) { break }
        Start-Sleep -Milliseconds 300
    }
    if (Test-Path $resPath) {
        $result = [IO.File]::ReadAllText($resPath, [Text.Encoding]::UTF8)
        "result=$result"
        if ($result -like '*a.txt*' -and $result -like '*b.txt*') {
            if ($selected -ge 2) { 'PASS MULTI UI + RESULT' } else { 'PASS MULTI RESULT (UI selection not automated)' }
            $exitCode = 0
        } else {
            "FAIL MULTI result=$result"
        }
    } else {
        'FAIL MULTI result missing'
    }
}
catch {
    "ERROR: $($_.Exception.Message)"
}
finally {
    if ($managed) {
        Get-Process FileFlow -ErrorAction SilentlyContinue | Stop-Process -Force
        [IO.File]::WriteAllText($statePath, $backup, $utf8)
    }
    if ($hostProc) { try { $hostProc.Kill() } catch {} }
}

exit $exitCode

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
public static class O32
{
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetDlgItem(IntPtr h, int id);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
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
    public static IntPtr FindDialog(uint pid, IntPtr exclude)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p != pid) return true;
            if (h == exclude) return true;
            if (!IsWindowVisible(h)) return true;
            var cb = new StringBuilder(128);
            GetClassNameW(h, cb, cb.Capacity);
            if (cb.ToString() != "#32770") return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }
    public static string Title(IntPtr h)
    {
        var sb = new StringBuilder(512);
        GetWindowTextW(h, sb, sb.Capacity);
        return sb.ToString();
    }
}
'@

function Find-ById($root, [string]$id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Invoke-El($el) {
    $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

$temp = $env:TEMP
$dir = Join-Path $temp 'ff_ow_e2e'
New-Item -ItemType Directory -Path $dir -Force | Out-Null
Set-Content -Path (Join-Path $dir 'exists.txt') -Value 'old' -Encoding UTF8
Remove-Item (Join-Path $dir 'result.txt') -ErrorAction SilentlyContinue

$hostPath = Join-Path $temp 'ff_ow_e2e_host.ps1'
$hostCode = @'
Add-Type -AssemblyName System.Windows.Forms
$dir = Join-Path $env:TEMP 'ff_ow_e2e'
$dlg = New-Object System.Windows.Forms.SaveFileDialog
$dlg.InitialDirectory = $dir
$dlg.FileName = 'exists.txt'
$dlg.Title = 'FF Overwrite Probe'
$r = $dlg.ShowDialog()
$out = if ($r -eq [System.Windows.Forms.DialogResult]::OK) { 'OK|' + $dlg.FileName } else { "Cancel|$r" }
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
        $picker = [O32]::FindTopLevel([uint32]$ff.Id, 'FF Overwrite Probe')
        if ($picker -ne [IntPtr]::Zero) { break }
    }
    "picker=$picker"
    if ($picker -eq [IntPtr]::Zero) { throw 'picker not found' }

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($picker)
    $nameBox = Find-ById $root 'FileNameBox'
    $target = Join-Path $dir 'exists.txt'
    $vp = $nameBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    $vp.SetValue($target)
    "nameBox=$($vp.Current.Value)"

    $confirm = Find-ById $root 'ConfirmBtn'
    Invoke-El $confirm
    'confirm invoked'

    $mb = [IntPtr]::Zero
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
        $mb = [O32]::FindDialog([uint32]$ff.Id, $ff.MainWindowHandle)
        if ($mb -ne [IntPtr]::Zero) { break }
    }
    "messagebox=$mb title=$([O32]::Title($mb))"
    if ($mb -eq [IntPtr]::Zero) { throw 'overwrite confirm not shown' }

    $yes = [O32]::GetDlgItem($mb, 6)
    "yes=$yes"
    if ($yes -ne [IntPtr]::Zero) {
        $null = [O32]::PostMessage($yes, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)
        'posted BM_CLICK to yes'
    } else {
        $mroot = [System.Windows.Automation.AutomationElement]::FromHandle($mb)
        $btnCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button)
        $btns = $mroot.FindAll([System.Windows.Automation.TreeScope]::Descendants, $btnCond)
        "uiaButtons=$($btns.Count)"
        Invoke-El $btns[0]
        'invoked first uia button'
    }

    $resPath = Join-Path $dir 'result.txt'
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $resPath) { break }
        Start-Sleep -Milliseconds 300
    }
    if (Test-Path $resPath) {
        $result = [IO.File]::ReadAllText($resPath, [Text.Encoding]::UTF8)
        "result=$result"
        if ($result -like 'OK|*exists.txt*') {
            'PASS OVERWRITE'
            $exitCode = 0
        } else {
            "FAIL OVERWRITE result=$result"
        }
    } else {
        'FAIL OVERWRITE result missing'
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

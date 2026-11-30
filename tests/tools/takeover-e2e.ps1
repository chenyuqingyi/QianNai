param(
  [Parameter(Mandatory=$true)][int]$TargetPid,
  [Parameter(Mandatory=$true)][ValidateSet('confirm','cancel','folder','save','saveext','types','closex','custom','vanish')][string]$Mode,
  [Parameter(Mandatory=$true)][string]$OutDir,
  [switch]$Screenshot
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms

Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;

public static class TkWin32
{
    public delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    public static string Title(IntPtr h)
    {
        var sb = new StringBuilder(512);
        GetWindowTextW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string ClassName(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassNameW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static IntPtr FindDialog(uint pid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p != pid) return true;
            if (ClassName(h) != "#32770") return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    public static IntPtr FindVisibleDialog(uint pid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p != pid) return true;
            if (!IsWindowVisible(h)) return true;
            if (ClassName(h) != "#32770") return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    public static IntPtr FindTopLevel(uint pid, IntPtr exclude, string titlePart)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            uint p;
            GetWindowThreadProcessId(h, out p);
            if (p != pid) return true;
            if (h == exclude) return true;
            if (!IsWindowVisible(h)) return true;
            string t = Title(h);
            if (t.Length == 0) return true;
            if (titlePart.Length > 0 && t.IndexOf(titlePart, StringComparison.OrdinalIgnoreCase) < 0) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }
}
'@

function Write-Log([string]$Text) {
    Write-Host $Text
    [IO.File]::AppendAllText($outFile, $Text + "`r`n", (New-Object Text.UTF8Encoding($false)))
}

function Find-ById($root, [string]$id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir | Out-Null }
$outFile = Join-Path $OutDir ("takeover-e2e-{0}.txt" -f $Mode)
Remove-Item -LiteralPath $outFile -ErrorAction SilentlyContinue

$nativeResult = Join-Path $OutDir ("takeover-native-{0}.txt" -f $Mode)
Remove-Item -LiteralPath $nativeResult -ErrorAction SilentlyContinue

$title = 'FF Takeover Test'

if ($Mode -eq 'folder' -or $Mode -eq 'custom') {
    $testsExe = Join-Path (Split-Path $PSScriptRoot -Parent) `
        'FileFlow.Tests\bin\Release\net8.0-windows10.0.19041.0\FileFlow.Tests.exe'
    if (-not (Test-Path -LiteralPath $testsExe)) {
        Write-Log ('FAIL tests exe missing: ' + $testsExe)
        exit 1
    }
    $dlgArgs = @('--folder-dialog', ('"{0}"' -f $title), ('"{0}"' -f $nativeResult))
    if ($Mode -eq 'custom') { $dlgArgs += '--custom' }
    $dlgProc = Start-Process -FilePath $testsExe -PassThru -ArgumentList $dlgArgs
}
else {
    if ($Mode -eq 'types') {
        $scriptName = 'takeover-save-multi.ps1'
    }
    elseif ($Mode -eq 'save' -or $Mode -eq 'saveext') {
        $scriptName = 'takeover-save.ps1'
    }
    else {
        $scriptName = 'takeover-dialog.ps1'
    }
    $scriptPath = Join-Path $PSScriptRoot $scriptName
    $startDir = if ($Mode -eq 'save' -or $Mode -eq 'saveext' -or $Mode -eq 'types') { 'C:\Windows\System32\drivers\etc' } else { 'C:\Windows' }
    $dlgProc = Start-Process -FilePath 'powershell.exe' -PassThru -ArgumentList @(
        '-NoProfile', '-STA', '-ExecutionPolicy', 'Bypass', '-File', ('"{0}"' -f $scriptPath),
        '-Dir', $startDir, '-Result', ('"{0}"' -f $nativeResult), '-Title', ('"{0}"' -f $title))
}

try {
    $native = [IntPtr]::Zero
    for ($i = 0; $i -lt 100; $i++) {
        Start-Sleep -Milliseconds 250
        $native = [TkWin32]::FindDialog([uint32]$dlgProc.Id)
        if ($native -ne [IntPtr]::Zero) { break }
    }
    if ($native -eq [IntPtr]::Zero) { Write-Log 'FAIL native dialog not found'; exit 1 }
    $r0 = New-Object TkWin32+RECT
    [TkWin32]::GetWindowRect($native, [ref]$r0) | Out-Null
    Write-Log ("native hwnd={0} class={1} title={2} visible={3} rect={4},{5},{6},{7}" -f `
        $native, [TkWin32]::ClassName($native), [TkWin32]::Title($native), [TkWin32]::IsWindowVisible($native), `
        $r0.Left, $r0.Top, $r0.Right, $r0.Bottom)

    if ($Mode -eq 'custom') {
        # 含自定义控件（模拟 Office）也应被接管
        $main = (Get-Process -Id $TargetPid).MainWindowHandle
        $pickerFound = [IntPtr]::Zero
        for ($i = 0; $i -lt 20; $i++) {
            Start-Sleep -Milliseconds 300
            $pickerFound = [TkWin32]::FindTopLevel([uint32]$TargetPid, $main, $title)
            if ($pickerFound -ne [IntPtr]::Zero) { break }
        }
        $nativeVisible = [TkWin32]::FindVisibleDialog([uint32]$dlgProc.Id)
        Write-Log ("custom: picker={0} (expect non-zero) nativeVisible={1} (expect 0) marker={2}" -f `
            $pickerFound, $nativeVisible, (Test-Path -LiteralPath ($nativeResult + '.marker')))

        if ($pickerFound -ne [IntPtr]::Zero) {
            $croot = [System.Windows.Automation.AutomationElement]::FromHandle($pickerFound)
            $cancelBtn = Find-ById $croot 'CancelBtn'
            if ($cancelBtn) {
                $cancelBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                Write-Log 'invoked cancel on custom dialog'
                Start-Sleep -Milliseconds 1200
            }
        }
        for ($i = 0; $i -lt 40; $i++) {
            Start-Sleep -Milliseconds 300
            if (Test-Path -LiteralPath $nativeResult) { break }
        }
        if (Test-Path -LiteralPath $nativeResult) {
            Write-Log ("nativeResult={0}" -f [IO.File]::ReadAllText($nativeResult, [Text.Encoding]::UTF8))
        }
        else {
            Write-Log 'WARN native result file missing'
        }
        Write-Log 'DONE'
        exit 0
    }

    $main = (Get-Process -Id $TargetPid).MainWindowHandle
    $picker = [IntPtr]::Zero
    for ($i = 0; $i -lt 100; $i++) {
        Start-Sleep -Milliseconds 250
        $picker = [TkWin32]::FindTopLevel([uint32]$TargetPid, $main, $title)
        if ($picker -ne [IntPtr]::Zero) { break }
    }
    if ($picker -eq [IntPtr]::Zero) { Write-Log 'FAIL picker window not found'; exit 1 }

    $r = New-Object TkWin32+RECT
    [TkWin32]::GetWindowRect($picker, [ref]$r) | Out-Null
    Start-Sleep -Milliseconds 500
    $visNative = [TkWin32]::FindVisibleDialog([uint32]$dlgProc.Id)
    Write-Log ("picker hwnd={0} rect={1},{2},{3},{4} visibleNativeAfterTakeover={5} mainHwnd={6}" -f `
        $picker, $r.Left, $r.Top, $r.Right, $r.Bottom, $visNative, $main)

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($picker)
    Write-Log ("picker.name={0}" -f $root.Current.Name)

    if ($Screenshot) {
        Add-Type -AssemblyName System.Drawing
        Add-Type -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
public static class TkShot
{
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    public static bool Capture(IntPtr h, string path)
    {
        RECT r;
        if (!GetWindowRect(h, out r)) return false;
        int w = r.Right - r.Left, ht = r.Bottom - r.Top;
        if (w <= 0 || ht <= 0) return false;
        using (var bmp = new Bitmap(w, ht))
        using (var g = Graphics.FromImage(bmp))
        {
            IntPtr dc = g.GetHdc();
            bool ok = PrintWindow(h, dc, 2);
            g.ReleaseHdc(dc);
            if (!ok) return false;
            bmp.Save(path, ImageFormat.Png);
        }
        return true;
    }
}
'@ -ReferencedAssemblies System.Drawing
        $png = Join-Path $OutDir ("takeover-window-{0}.png" -f $Mode)
        $ok = [TkShot]::Capture($picker, $png)
        Write-Log ("screenshot={0} path={1}" -f $ok, $png)
    }

    if ($Mode -eq 'vanish') {
        Write-Log 'killing source dialog process'
        try { $dlgProc.Kill() } catch { }
        Start-Sleep -Milliseconds 1600
        $after = [TkWin32]::FindTopLevel([uint32]$TargetPid, $main, $title)
        Write-Log ("pickerAfterSourceClosed={0} (expect 0)" -f $after)
        Write-Log 'DONE'
        exit 0
    }

    if ($Mode -eq 'types') {
        $typeText = Find-ById $root 'FileTypeText'
        $typeBtn = Find-ById $root 'FileTypeBtn'
        Write-Log ("types mode: typeLabel={0}" -f $(if ($typeText) { $typeText.Current.Name } else { 'MISSING' }))

        if ($typeBtn) {
            $menuCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Menu)
            $miCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::MenuItem)
            $typeBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            Start-Sleep -Milliseconds 800
            $menu = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst(
                [System.Windows.Automation.TreeScope]::Descendants, $menuCond)
            if ($menu) {
                $items = $menu.FindAll([System.Windows.Automation.TreeScope]::Children, $miCond)
                $names = @()
                foreach ($it in $items) { $names += $it.Current.Name }
                Write-Log ("types menu count={0} names={1}" -f $items.Count, ($names -join ' | '))
                foreach ($it in $items) {
                    if ($it.Current.Name -eq $typeText.Current.Name) {
                        $it.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                        break
                    }
                }
                Start-Sleep -Milliseconds 600
            }
            else {
                Write-Log 'types menu not found'
            }
        }

        $edit = Find-ById $root 'FileNameBox'
        if ($null -eq $edit) { Write-Log 'FAIL FileNameBox not found'; exit 1 }
        $vp = $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $vp.SetValue((Join-Path $env:PUBLIC 'ff-types-test.txt'))

        $confirm = Find-ById $root 'ConfirmBtn'
        if ($null -eq $confirm) { Write-Log 'FAIL ConfirmBtn not found'; exit 1 }
        $confirm.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Log 'invoked confirm'
    }
    elseif ($Mode -eq 'closex') {
        Write-Log 'closing picker via WM_CLOSE'
        [TkWin32]::PostMessage($picker, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
        Start-Sleep -Milliseconds 1400
        $vis = [TkWin32]::FindVisibleDialog([uint32]$dlgProc.Id)
        Write-Log ("after closeX: visibleNative={0} (expect 0)" -f $vis)
    }
    elseif ($Mode -eq 'confirm' -or $Mode -eq 'save' -or $Mode -eq 'saveext') {
        $edit = Find-ById $root 'FileNameBox'
        if ($null -eq $edit) { Write-Log 'FAIL FileNameBox not found'; exit 1 }
        $vp = $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)

        if ($Mode -eq 'saveext') {
            $btn = Find-ById $root 'ConfirmBtn'
            $typeText = Find-ById $root 'FileTypeText'
            Write-Log ("saveext mode: confirmLabel={0} typeLabel={1}" -f `
                $btn.Current.Name, $(if ($typeText) { $typeText.Current.Name } else { 'MISSING' }))
            $vp.SetValue((Join-Path $env:PUBLIC 'ff-noext'))
        }
        elseif ($Mode -eq 'save') {
            $btn = Find-ById $root 'ConfirmBtn'
            $typeText = Find-ById $root 'FileTypeText'
            $typeBtn = Find-ById $root 'FileTypeBtn'
            $listEl = Find-ById $root 'FileList'
            $diCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::DataItem)
            $menuCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Menu)
            $miCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::MenuItem)

            function Get-ListRows {
                if ($null -eq $listEl) { return -1 }
                return $listEl.FindAll([System.Windows.Automation.TreeScope]::Children, $diCond).Count
            }
            function Get-ListNames {
                $names = @()
                foreach ($d in $listEl.FindAll([System.Windows.Automation.TreeScope]::Children, $diCond)) {
                    $names += $d.Current.Name
                }
                return ($names -join ',')
            }
            function Open-TypeMenu {
                $typeBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                Start-Sleep -Milliseconds 700
                return [System.Windows.Automation.AutomationElement]::RootElement.FindFirst(
                    [System.Windows.Automation.TreeScope]::Descendants, $menuCond)
            }

            $rowsInitial = Get-ListRows
            Write-Log ("save mode: prefill={0} confirmLabel={1} typeLabel={2} typeBtn={3} rowsOnOpen={4}" -f `
                $vp.Current.Value, $btn.Current.Name, $(if ($typeText) { $typeText.Current.Name } else { 'MISSING' }), ($null -ne $typeBtn), $rowsInitial)

            if ($typeBtn) {
                function Switch-Type([string]$excludeLabel) {
                    for ($attempt = 0; $attempt -lt 2; $attempt++) {
                        try { $picker.SetFocus() } catch { }
                        Start-Sleep -Milliseconds 250
                        $tb = Find-ById $root 'FileTypeBtn'
                        if ($null -eq $tb) { continue }
                        $tb.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                        $items = $null
                        for ($i = 0; $i -lt 10; $i++) {
                            Start-Sleep -Milliseconds 300
                            $m = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst(
                                [System.Windows.Automation.TreeScope]::Descendants, $menuCond)
                            if ($null -eq $m) { continue }
                            if ($m.Current.IsOffscreen) { continue }
                            $tmp = $m.FindAll([System.Windows.Automation.TreeScope]::Children, $miCond)
                            if ($tmp.Count -ge 2) { $items = $tmp; break }
                        }
                        if ($null -eq $items) { continue }
                        foreach ($it in $items) {
                            if ($it.Current.Name -ne $excludeLabel) {
                                $it.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                                Start-Sleep -Milliseconds 1000
                                return
                            }
                        }
                    }
                    Write-Log 'type switch failed'
                }

                # 切到另一个类型（菜单第二项），列表内容应随之变化
                Switch-Type $typeText.Current.Name
                $lblAll = Find-ById $root 'FileTypeText'
                Write-Log ("other type: typeLabel={0} rows={1} names={2}" -f `
                    $(if ($lblAll) { $lblAll.Current.Name } else { 'MISSING' }), (Get-ListRows), (Get-ListNames))

                if ($Screenshot) {
                    $pngAll = Join-Path $OutDir 'takeover-window-save-allfiles.png'
                    [TkShot]::Capture($picker, $pngAll) | Out-Null
                    Write-Log ("screenshot(all files)={0}" -f $pngAll)
                }

                # 再切回原类型，列表应变回空
                if ($lblAll) { Switch-Type $lblAll.Current.Name }
                $lblTxt = Find-ById $root 'FileTypeText'
                Write-Log ("back to original type: typeLabel={0} rows={1} names={2}" -f `
                    $(if ($lblTxt) { $lblTxt.Current.Name } else { 'MISSING' }), (Get-ListRows), (Get-ListNames))
            }

            $vp.SetValue((Join-Path $env:PUBLIC 'ff-save-test.txt'))
        }
        else {
            $vp.SetValue('C:\Windows\notepad.exe')
        }

        $btn = Find-ById $root 'ConfirmBtn'
        if ($null -eq $btn) { Write-Log 'FAIL ConfirmBtn not found'; exit 1 }
        $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Log 'invoked confirm'
    }
    elseif ($Mode -eq 'folder') {
        $edit = Find-ById $root 'FileNameBox'
        Write-Log ("folder mode: FileNameBox present={0} (expect False)" -f ($null -ne $edit))

        $btn = Find-ById $root 'ConfirmBtn'
        if ($null -eq $btn) { Write-Log 'FAIL ConfirmBtn not found'; exit 1 }
        Write-Log ("folder mode: confirm label={0}" -f $btn.Current.Name)
        $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Log 'invoked folder confirm'
    }
    else {
        $btn = Find-ById $root 'CancelBtn'
        if ($null -eq $btn) { Write-Log 'FAIL CancelBtn not found'; exit 1 }
        $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Log 'invoked cancel'

        Start-Sleep -Milliseconds 1400
        $restored = [TkWin32]::FindVisibleDialog([uint32]$dlgProc.Id)
        Write-Log ("after cancel: visibleNative={0} (expect 0) pickerAlive={1}" -f `
            $restored, ([TkWin32]::FindTopLevel([uint32]$TargetPid, $main, $title) -ne [IntPtr]::Zero))
        if ($restored -ne [IntPtr]::Zero) {
            [TkWin32]::PostMessage($restored, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
        }
    }

    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 300
        if (Test-Path -LiteralPath $nativeResult) { break }
    }

    if (Test-Path -LiteralPath $nativeResult) {
        $text = [IO.File]::ReadAllText($nativeResult, [Text.Encoding]::UTF8)
        Write-Log ("nativeResult={0}" -f $text)
    }
    else {
        Write-Log 'WARN native result file missing'
    }

    Start-Sleep -Milliseconds 800
    $still = [TkWin32]::FindTopLevel([uint32]$TargetPid, $main, $title)
    Write-Log ("pickerAfter={0}" -f $still)
    Write-Log 'DONE'
}
finally {
    if (-not $dlgProc.HasExited) {
        try { $dlgProc.Kill() } catch { }
    }
}

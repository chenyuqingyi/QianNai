param(
  [string]$Exe = "C:\Users\24580\WorkBuddy\2026-11-04-17-44-33\FileFlow\bin\Debug\net8.0-windows10.0.19041.0\FileFlow.exe"
)

$ErrorActionPreference = "SilentlyContinue"
Get-Process -Name FileFlow | ForEach-Object { try { $_.Kill() } catch {} }
Start-Sleep -Milliseconds 500

$env:FF_DEV_SELECT = ".txt"
$env:FF_DEV_OPENWITH = "1"

$p = Start-Process -FilePath $Exe -PassThru
Start-Sleep -Seconds 4

Add-Type -TypeDefinition @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public class WinEnum9 {
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  public delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
}
"@

$targetPid = $p.Id
$results = New-Object System.Collections.ArrayList
$cb = {
  param($h, $l)
  if ([WinEnum9]::IsWindowVisible($h)) {
    [uint32]$wpid = 0
    [WinEnum9]::GetWindowThreadProcessId($h, [ref]$wpid) | Out-Null
    # 只看 FileFlow 进程 + 系统 shell 相关进程，避免刷屏
    $cls = New-Object System.Text.StringBuilder 256
    [WinEnum9]::GetClassName($h, $cls, 256) | Out-Null
    $title = New-Object System.Text.StringBuilder 256
    [WinEnum9]::GetWindowText($h, $title, 256) | Out-Null
    $c = $cls.ToString(); $t = $title.ToString()
    if ($wpid -eq $targetPid -or $c -eq "#32770" -or $t -match "打开|选择|open|txt|FileFlow") {
      [void]$results.Add("pid=$wpid class=$c title='$t'")
    }
  }
  return $true
}
[WinEnum9]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null

Write-Output ("exited=" + $p.HasExited + " responding=" + $p.Responding)
Write-Output "=== windows ==="
foreach ($r in $results) { Write-Output ("  " + $r) }

Remove-Item Env:\FF_DEV_SELECT
Remove-Item Env:\FF_DEV_OPENWITH
try { $p.Kill() } catch {}

param(
  [Parameter(Mandatory=$true)][string]$Exe
)

Add-Type -AssemblyName System.Windows.Forms

if (-not ("W32" -as [type])) {
Add-Type @'
using System;
using System.Runtime.InteropServices;
public class W32 {
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
}
'@
}

$env:FF_DEV_SYSMENU = "1"
$p = Start-Process -FilePath $Exe -PassThru

Start-Sleep -Seconds 3.5
$p.Refresh()
Write-Output ("after menu open: responding=" + $p.Responding + " exited=" + $p.HasExited)

[W32]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 300
[W32]::keybd_event(0x1B, 0, 0, [IntPtr]::Zero)
[W32]::keybd_event(0x1B, 0, 2, [IntPtr]::Zero)

# wait and watch for exit + exit code
for ($i = 0; $i -lt 6; $i++) {
  Start-Sleep -Milliseconds 500
  $p.Refresh()
  Write-Output ("t+" + (($i+1)*0.5) + "s responding=" + $p.Responding + " exited=" + $p.HasExited)
  if ($p.HasExited) { break }
}

if ($p.HasExited) {
  Write-Output ("exit code: " + $p.ExitCode)
} else {
  Write-Output ("still running - alive and responding, no hang")
  try { $p.Kill() } catch {}
}

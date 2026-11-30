param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out
)

Add-Type -AssemblyName System.Drawing

if (-not ("W32S" -as [type])) {
  Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class W32S {
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int nIndex);
}
"@
}

$sw = [W32S]::GetSystemMetrics(78)
$sh = [W32S]::GetSystemMetrics(79)

$env:FF_DEV_SETTINGS = "1"

$proc = Start-Process -FilePath $Exe -PassThru

$h = [IntPtr]::Zero
for ($i = 0; $i -lt 15; $i++) {
  Start-Sleep -Milliseconds 200
  $proc.Refresh()
  if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { $h = $proc.MainWindowHandle; break }
}
if ($h -ne [IntPtr]::Zero) {
  [void][W32S]::ShowWindow($h, 9)
  [void][W32S]::SetForegroundWindow($h)
}

Start-Sleep -Seconds 2
$proc.Refresh()
Write-Output ("responding=" + $proc.Responding + " exited=" + $proc.HasExited)

$bmp = New-Object System.Drawing.Bitmap ([int]$sw), ([int]$sh)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen(0, 0, 0, 0, $bmp.Size)
$g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output "captured -> $Out"

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 500
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }

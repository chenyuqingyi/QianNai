param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out,
  [string]$Mode = "item"
)

Add-Type -AssemblyName System.Drawing

if (-not ("Win32Test" -as [type])) {
  Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class Win32Test {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int nIndex);
}
"@
}

$sw = [Win32Test]::GetSystemMetrics(78)
$sh = [Win32Test]::GetSystemMetrics(79)
$sx = [Win32Test]::GetSystemMetrics(76)
$sy = [Win32Test]::GetSystemMetrics(77)
Write-Output ("metrics: sw=$sw sh=$sh sx=$sx sy=$sy")

# place cursor at upper-center so the menu has room to expand down-right
$cx = [int]($sx + $sw * 0.40)
$cy = [int]($sy + $sh * 0.34)
Write-Output ("target cursor: cx=$cx cy=$cy")
$ok = [Win32Test]::SetCursorPos($cx, $cy)
Write-Output ("SetCursorPos -> " + $ok)

if ($Mode -eq "item") { $env:FF_DEV_WIN11MENU = "1" }
else { $env:FF_DEV_WIN11EMPTY = "1" }

$proc = Start-Process -FilePath $Exe -PassThru

# wait for the window and activate it before the menu pops (~1.8s)
$h = [IntPtr]::Zero
for ($i = 0; $i -lt 15; $i++) {
  Start-Sleep -Milliseconds 200
  $proc.Refresh()
  if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { $h = $proc.MainWindowHandle; break }
}
if ($h -ne [IntPtr]::Zero) {
  [void][Win32Test]::ShowWindow($h, 9)
  [void][Win32Test]::SetForegroundWindow($h)
  Write-Output ("activated hwnd=" + $h)
} else {
  Write-Output "no main window handle"
}

Start-Sleep -Seconds 3
$proc.Refresh()
Write-Output ("responding=" + $proc.Responding + " exited=" + $proc.HasExited)

$bmp = New-Object System.Drawing.Bitmap ([int]$sw), ([int]$sh)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen([int]$sx, [int]$sy, 0, 0, $bmp.Size)
$g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output "captured -> $Out"

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 500
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }

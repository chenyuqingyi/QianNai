param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out,
  [int]$Row = 2,
  [int]$RowOffset = 145,
  [int]$Wait = 2500
)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

if (-not ("W32" -as [type])) {
Add-Type @'
using System;
using System.Runtime.InteropServices;
public class W32 {
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
}
'@
}

$proc = Start-Process -FilePath $Exe -PassThru
Start-Sleep -Milliseconds $Wait
$h = [IntPtr]::Zero
for ($i = 0; $i -lt 60; $i++) {
  $proc.Refresh()
  if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { $h = $proc.MainWindowHandle; break }
  Start-Sleep -Milliseconds 100
}
if ($h -eq [IntPtr]::Zero) { Write-Output "no window"; $proc.Kill(); exit 1 }
[W32]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 400

$r = New-Object W32+RECT
[W32]::GetWindowRect($h, [ref]$r) | Out-Null

# hover over a row, then leave the window
[W32]::SetCursorPos(($r.Left + 400), ($r.Top + $RowOffset + 34 * $Row)) | Out-Null
Start-Sleep -Milliseconds 700
foreach ($pt in @(@(1400, 950), @(900, 1000), @(20, 20))) {
  [W32]::SetCursorPos($pt[0], $pt[1]) | Out-Null
  Start-Sleep -Milliseconds 250
}

$b = [System.Windows.Forms.SystemInformation]::VirtualScreen
$bmp = New-Object System.Drawing.Bitmap ($b.Width), ($b.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($b.X, $b.Y, 0, 0, $bmp.Size)
$g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 700
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }
Write-Output "hover-cleared test done"

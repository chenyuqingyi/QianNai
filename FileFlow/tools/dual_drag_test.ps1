param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out,
  [Parameter(Mandatory=$true)][int]$FromRow,
  [int]$Wait = 3200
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
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
  public const uint LEFTDOWN = 0x0002;
  public const uint LEFTUP = 0x0004;
}
'@
}

$proc = Start-Process -FilePath $Exe -PassThru
Start-Sleep -Milliseconds $Wait
if ($proc.HasExited) { Write-Output "exited early"; exit 1 }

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
$w = $r.Right - $r.Left
Write-Output ("window rect: {0},{1} {2}x{3}" -f $r.Left, $r.Top, $w, ($r.Bottom-$r.Top))

# sidebar 238, splitter 5, left/right pane each ~ (w-238-5)/2
$rightCenter = 238 + 5 + [int](($w - 238 - 5) / 2) + [int](($w - 238 - 5) / 4)
$xFrom = $r.Left + 300
$yFrom = $r.Top + 145 + 34 * $FromRow
$xTo   = $r.Left + $rightCenter
$yTo   = $r.Top + 420

Write-Output ("drag {0},{1} -> {2},{3}" -f $xFrom, $yFrom, $xTo, $yTo)

[W32]::SetCursorPos($xFrom, $yFrom) | Out-Null
Start-Sleep -Milliseconds 250
[W32]::mouse_event([W32]::LEFTDOWN, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds 200

for ($i = 1; $i -le 14; $i++) {
  $px = [int]($xFrom + ($xTo - $xFrom) * $i / 14)
  $py = [int]($yFrom + ($yTo - $yFrom) * $i / 14)
  [W32]::SetCursorPos($px, $py) | Out-Null
  Start-Sleep -Milliseconds 70
}
Start-Sleep -Milliseconds 500

$b = [System.Windows.Forms.SystemInformation]::VirtualScreen
$bmp = New-Object System.Drawing.Bitmap ($b.Width), ($b.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($b.X, $b.Y, 0, 0, $bmp.Size)
$g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()

[W32]::mouse_event([W32]::LEFTUP, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds 400
Start-Sleep -Milliseconds 1000

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 800
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }
Write-Output "drag done"

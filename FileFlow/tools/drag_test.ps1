param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out,
  [Parameter(Mandatory=$true)][int]$FromRow,
  [Parameter(Mandatory=$true)][int]$ToRow,
  [int]$Wait = 2200,
  [int]$RowOffset = 145,
  [switch]$HoldCtrl,
  [int]$ToScreenX = 0,
  [int]$ToScreenY = 0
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
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
  public const byte VK_CONTROL = 0x11;
  public const uint KEYUP = 0x0002;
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
Write-Output ("window rect: {0},{1} {2}x{3}" -f $r.Left, $r.Top, ($r.Right-$r.Left), ($r.Bottom-$r.Top))

# first row centre measured at rect.Top + 145, row height 34
$yFrom = $r.Top + $RowOffset + 34 * $FromRow
$yTo   = $r.Top + $RowOffset + 34 * $ToRow
$x     = $r.Left + 300
$xTo   = $x
if ($ToScreenX -ne 0) { $xTo = $ToScreenX }
if ($ToScreenY -ne 0) { $yTo = $ToScreenY }
Write-Output ("drag {0},{1} -> {2},{3}" -f $x, $yFrom, $xTo, $yTo)

[W32]::SetCursorPos($x, $yFrom) | Out-Null
Start-Sleep -Milliseconds 250
if ($HoldCtrl) { [W32]::keybd_event([W32]::VK_CONTROL, 0, 0, [IntPtr]::Zero) | Out-Null; Start-Sleep -Milliseconds 150 }
[W32]::mouse_event([W32]::LEFTDOWN, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds 200

for ($i = 1; $i -le 12; $i++) {
  $px = [int]($x + ($xTo - $x) * $i / 12)
  $py = [int]($yFrom + ($yTo - $yFrom) * $i / 12)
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
if ($HoldCtrl) { [W32]::keybd_event([W32]::VK_CONTROL, 0, [W32]::KEYUP, [IntPtr]::Zero) | Out-Null }
Start-Sleep -Milliseconds 1000

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 800
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }
Write-Output "drag done"

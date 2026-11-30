param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out,
  [string]$Key = "",
  [switch]$CtrlShiftI,
  [switch]$ClickFirstRow,
  [int]$MiddleClickRow = -1,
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
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
  public const uint LEFTDOWN = 0x0002;
  public const uint LEFTUP = 0x0004;
  public const uint MIDDLEDOWN = 0x0020;
  public const uint MIDDLEUP = 0x0040;
  public const uint KEYUP = 0x0002;
  public const byte VK_CONTROL = 0x11;
  public const byte VK_SHIFT = 0x10;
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
Start-Sleep -Milliseconds 500

$r = New-Object W32+RECT
[W32]::GetWindowRect($h, [ref]$r) | Out-Null
$x = $r.Left + 300
$rowY = $r.Top + $RowOffset

if ($ClickFirstRow) {
  [W32]::SetCursorPos($x, $rowY) | Out-Null
  Start-Sleep -Milliseconds 200
  [W32]::mouse_event([W32]::LEFTDOWN, 0, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 60
  [W32]::mouse_event([W32]::LEFTUP, 0, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 500
  Write-Output "clicked first row"
}

if ($Key -ne "") {
  # focus list by clicking a row first? press key directly - list has focus on startup
  $vk = [byte][char]$Key.ToUpper()
  [W32]::keybd_event($vk, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 60
  [W32]::keybd_event($vk, 0, [W32]::KEYUP, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 600
  Write-Output ("sent key: " + $Key)
}

if ($CtrlShiftI) {
  [W32]::keybd_event([W32]::VK_CONTROL, 0, 0, [IntPtr]::Zero)
  [W32]::keybd_event([W32]::VK_SHIFT, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 120
  [W32]::keybd_event(0x49, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 80
  [W32]::keybd_event(0x49, 0, [W32]::KEYUP, [IntPtr]::Zero)
  [W32]::keybd_event([W32]::VK_SHIFT, 0, [W32]::KEYUP, [IntPtr]::Zero)
  [W32]::keybd_event([W32]::VK_CONTROL, 0, [W32]::KEYUP, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 600
  Write-Output "sent ctrl+shift+i"
}

if ($MiddleClickRow -ge 0) {
  $y = $rowY + 34 * $MiddleClickRow
  [W32]::SetCursorPos($x, $y) | Out-Null
  Start-Sleep -Milliseconds 250
  [W32]::mouse_event([W32]::MIDDLEDOWN, 0, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 80
  [W32]::mouse_event([W32]::MIDDLEUP, 0, 0, 0, [IntPtr]::Zero)
  Start-Sleep -Milliseconds 1500
  Write-Output ("middle clicked row " + $MiddleClickRow)
  $count = (Get-Process -Name FileFlow -ErrorAction SilentlyContinue | Measure-Object).Count
  Write-Output ("FileFlow processes: " + $count)
}

$proc.Refresh()
Write-Output ("responding after keys: " + $proc.Responding + "  cpu=" + $proc.TotalProcessorTime.TotalMilliseconds)

# park the cursor outside the window; step through points so WPF updates hover state
foreach ($pt in @(@(1400, 900), @(900, 950), @(20, 20))) {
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
Start-Sleep -Milliseconds 800
Get-Process -Name FileFlow -ErrorAction SilentlyContinue | ForEach-Object { try { $_.Kill() } catch {} }
Write-Output "done"

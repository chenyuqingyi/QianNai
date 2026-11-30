param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out
)

Add-Type -AssemblyName System.Drawing

if (-not ("W32M" -as [type])) {
  Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class W32M {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int nIndex);
  public const uint LEFTDOWN = 0x0002;
  public const uint LEFTUP   = 0x0004;
  public static void Click(int x, int y) {
    SetCursorPos(x, y);
    System.Threading.Thread.Sleep(150);
    mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
    System.Threading.Thread.Sleep(60);
    mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
  }
}
"@
}

$sw = [W32M]::GetSystemMetrics(78)
$sh = [W32M]::GetSystemMetrics(79)

# empty menu: cursor at (1024,490), menu 232x383 -> "more options" near bottom center
$mx = 1024
$my = 490
[void][W32M]::SetCursorPos($mx, $my)

$env:FF_DEV_WIN11EMPTY = "1"

$proc = Start-Process -FilePath $Exe -PassThru

$h = [IntPtr]::Zero
for ($i = 0; $i -lt 15; $i++) {
  Start-Sleep -Milliseconds 200
  $proc.Refresh()
  if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { $h = $proc.MainWindowHandle; break }
}
if ($h -ne [IntPtr]::Zero) {
  [void][W32M]::ShowWindow($h, 9)
  [void][W32M]::SetForegroundWindow($h)
}

# wait for the custom menu to pop
Start-Sleep -Seconds 2

# click "more options" (menu bottom center, ~y=my+383-20)
[W32M]::Click($mx + 116, $my + 345)
Start-Sleep -Seconds 2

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

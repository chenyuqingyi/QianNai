param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$OutDir
)

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

if (-not ("W32Q" -as [type])) {
  Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class W32Q {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int nIndex);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  public const uint LEFTDOWN = 0x0002;
  public const uint LEFTUP   = 0x0004;
  public static void Click(int x, int y) {
    SetCursorPos(x, y);
    System.Threading.Thread.Sleep(120);
    mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
    System.Threading.Thread.Sleep(50);
    mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
  }
}
"@
}

$sw = [W32Q]::GetSystemMetrics(78)
$sh = [W32Q]::GetSystemMetrics(79)

$env:FF_DEV_SETTINGS = "1"
$proc = Start-Process -FilePath $Exe -PassThru

$h = [IntPtr]::Zero
for ($i = 0; $i -lt 20; $i++) {
  Start-Sleep -Milliseconds 250
  $proc.Refresh()
  if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { $h = $proc.MainWindowHandle; break }
}
if ($h -ne [IntPtr]::Zero) {
  [void][W32Q]::ShowWindow($h, 9)
  [void][W32Q]::SetForegroundWindow($h)
}

Start-Sleep -Seconds 2

# the modal settings window becomes foreground after opening
$dlg = [W32Q]::GetForegroundWindow()
$r = New-Object W32Q+RECT
[void][W32Q]::GetWindowRect($dlg, [ref]$r)
$dw = $r.Right - $r.Left
$dh = $r.Bottom - $r.Top
Write-Output ("foreground window: " + $r.Left + "," + $r.Top + " " + $dw + "x" + $dh)

if ($dw -lt 600 -or $dw -gt 1000) {
  Write-Output "foreground is not the settings dialog, aborting"
  try { $proc.Kill() } catch {}
  exit 2
}

# nav items start at y = top + 67 (border15 + panel18 + title20 + margin14), each item 31 high
for ($k = 0; $k -lt 5; $k++) {
  $cx = [int]($r.Left + 10 + 15 + 60)
  $cy = [int]($r.Top + 67 + $k * 31 + 15)
  [W32Q]::Click($cx, $cy)
  Start-Sleep -Milliseconds 650

  $out = Join-Path $OutDir ("page_" + ($k + 1) + ".png")
  $bmp = New-Object System.Drawing.Bitmap ([int]$sw), ([int]$sh)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen(0, 0, 0, 0, $bmp.Size)
  $g.Dispose()
  $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
  $bmp.Dispose()
  Write-Output ("captured page " + ($k + 1) + " at " + $cx + "," + $cy + " -> " + $out)
}

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 500
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }

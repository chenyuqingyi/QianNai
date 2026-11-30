param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$OutDir
)

Add-Type -AssemblyName System.Drawing

if (-not ("W32Print" -as [type])) {
  Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class W32Print {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint data, UIntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  public const uint LEFTDOWN = 0x0002;
  public const uint LEFTUP   = 0x0004;
  public static void Click(int x, int y) {
    SetCursorPos(x, y);
    System.Threading.Thread.Sleep(120);
    mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
    System.Threading.Thread.Sleep(50);
    mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
  }
  public static IntPtr FindBySize(uint pid, int minW, int maxW, int minH, int maxH) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, l) => {
      uint p; GetWindowThreadProcessId(h, out p);
      if (p != pid || !IsWindowVisible(h)) return true;
      RECT r; GetWindowRect(h, out r);
      int w = r.Right - r.Left, hh = r.Bottom - r.Top;
      if (w >= minW && w <= maxW && hh >= minH && hh <= maxH) { found = h; return false; }
      return true;
    }, IntPtr.Zero);
    return found;
  }
}
"@
}

$env:FF_DEV_SETTINGS = "1"
$proc = Start-Process -FilePath $Exe -PassThru

$h = [IntPtr]::Zero
for ($i = 0; $i -lt 20; $i++) {
  Start-Sleep -Milliseconds 250
  $proc.Refresh()
  if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { $h = $proc.MainWindowHandle; break }
}
if ($h -ne [IntPtr]::Zero) {
  [void][W32Print]::ShowWindow($h, 9)
  [void][W32Print]::SetForegroundWindow($h)
}

Start-Sleep -Seconds 2

$dlg = [W32Print]::FindBySize([uint32]$proc.Id, 700, 900, 500, 750)
if ($dlg -eq [IntPtr]::Zero) { Write-Output "settings window not found"; try { $proc.Kill() } catch {}; exit 2 }

$r = New-Object W32Print+RECT
[void][W32Print]::GetWindowRect($dlg, [ref]$r)
$w = $r.Right - $r.Left
$hh = $r.Bottom - $r.Top
Write-Output ("settings window at " + $r.Left + "," + $r.Top + " " + $w + "x" + $hh)

for ($k = 0; $k -lt 5; $k++) {
  [void][W32Print]::SetForegroundWindow($dlg)
  Start-Sleep -Milliseconds 250
  $cx = [int]($r.Left + 10 + 15 + 60)
  $cy = [int]($r.Top + 67 + $k * 31 + 15)
  [W32Print]::Click($cx, $cy)
  Start-Sleep -Milliseconds 700

  $out = Join-Path $OutDir ("win_" + ($k + 1) + ".png")
  $bmp = New-Object System.Drawing.Bitmap([int]$w, [int]$hh)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $hdc = $g.GetHdc()
  $ok = [W32Print]::PrintWindow($dlg, $hdc, 2)
  $g.ReleaseHdc($hdc)
  $g.Dispose()
  $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
  $bmp.Dispose()
  Write-Output ("page " + ($k + 1) + " printwindow=" + $ok + " -> " + $out)
}

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 500
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }

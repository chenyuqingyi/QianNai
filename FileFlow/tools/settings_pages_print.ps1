param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$OutDir
)

Add-Type -AssemblyName System.Drawing

if (-not ("W32Page" -as [type])) {
  Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class W32Page {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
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

for ($page = 0; $page -lt 5; $page++) {
  $env:FF_DEV_SETTINGS = "1"
  $env:FF_DEV_SETTINGS_PAGE = "$page"
  New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
  $proc = Start-Process -FilePath $Exe -PassThru

  $h = [IntPtr]::Zero
  for ($i = 0; $i -lt 20; $i++) {
    Start-Sleep -Milliseconds 250
    $proc.Refresh()
    if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { $h = $proc.MainWindowHandle; break }
  }
  if ($h -ne [IntPtr]::Zero) {
    [void][W32Page]::ShowWindow($h, 9)
    [void][W32Page]::SetForegroundWindow($h)
  }
  Start-Sleep -Seconds 2

  $dlg = [W32Page]::FindBySize([uint32]$proc.Id, 700, 900, 500, 750)
  if ($dlg -eq [IntPtr]::Zero) {
    Write-Output ("page " + $page + " dialog not found")
  } else {
    [void][W32Page]::SetForegroundWindow($dlg)
    Start-Sleep -Milliseconds 300
    $r = New-Object W32Page+RECT
    [void][W32Page]::GetWindowRect($dlg, [ref]$r)
    $w = $r.Right - $r.Left
    $hh = $r.Bottom - $r.Top
    $out = Join-Path $OutDir ("p_" + $page + ".png")
    $bmp = New-Object System.Drawing.Bitmap([int]$w, [int]$hh)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen([int]$r.Left, [int]$r.Top, 0, 0, $bmp.Size)
    $g.Dispose()
    $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Output ("page " + $page + " -> " + $out)
  }

  try { $proc.CloseMainWindow() | Out-Null } catch {}
  Start-Sleep -Milliseconds 400
  if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }
  Start-Sleep -Milliseconds 300
}

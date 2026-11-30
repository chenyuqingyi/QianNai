param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out,
  [int]$Wait = 4000,
  [string]$Title = "",
  [switch]$Keep
)

Add-Type -AssemblyName System.Drawing

if (-not ("Shot.Win" -as [type])) {
  Add-Type -TypeDefinition @"
using System;
using System.Text;
using System.Runtime.InteropServices;
namespace Shot {
  public class Win {
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);

    public static IntPtr FindByTitle(uint pid, string title) {
      IntPtr found = IntPtr.Zero;
      EnumWindows(delegate(IntPtr h, IntPtr l) {
        uint p; GetWindowThreadProcessId(h, out p);
        if (p != pid) return true;
        if (!IsWindowVisible(h)) return true;
        var sb = new StringBuilder(512);
        GetWindowTextW(h, sb, 512);
        string t = sb.ToString();
        if (title.Length == 0 || t == title || t.Contains(title)) { found = h; return false; }
        return true;
      }, IntPtr.Zero);
      return found;
    }
  }
}
"@
}

$swStart = [System.Diagnostics.Stopwatch]::StartNew()
$proc = Start-Process -FilePath $Exe -PassThru
$handle = [IntPtr]::Zero

for ($i = 0; $i -lt 60; $i++) {
  Start-Sleep -Milliseconds 250
  $proc.Refresh()
  if ($proc.HasExited) { Write-Output "process exited early: $($proc.ExitCode)"; exit 1 }
  $h = [Shot.Win]::FindByTitle([uint32]$proc.Id, $Title)
  if ($h -ne [IntPtr]::Zero) { $handle = $h; $swStart.Stop(); Write-Output ("time-to-window: " + $swStart.ElapsedMilliseconds + " ms"); break }
}
if ($handle -eq [IntPtr]::Zero) { Write-Output "window not found (title='$Title')"; exit 2 }

[void][Shot.Win]::ShowWindow($handle, 5)
[void][Shot.Win]::SetForegroundWindow($handle)
Start-Sleep -Milliseconds $Wait

$rect = New-Object Shot.Win+RECT
[void][Shot.Win]::GetWindowRect($handle, [ref]$rect)
$w = $rect.Right - $rect.Left
$h = $rect.Bottom - $rect.Top
Write-Output "window ${w}x${h}"

$bmp = New-Object System.Drawing.Bitmap ($w, $h)
$gfx = [System.Drawing.Graphics]::FromImage($bmp)
$gfx.Clear([System.Drawing.Color]::FromArgb(255, 32, 34, 40))
$hdc = $gfx.GetHdc()
$ok = [Shot.Win]::PrintWindow($handle, $hdc, 2)
$gfx.ReleaseHdc($hdc)
$gfx.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output "captured=$ok -> $Out"

if (-not $Keep) {
  Start-Sleep -Milliseconds 200
  try { $proc.CloseMainWindow() | Out-Null } catch {}
  Start-Sleep -Milliseconds 700
  if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }
  Write-Output "closed"
} else {
  Write-Output "pid=$($proc.Id)"
}

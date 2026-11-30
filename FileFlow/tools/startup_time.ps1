param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [int]$Runs = 3
)

if (-not ("T.Win" -as [type])) {
  Add-Type -TypeDefinition @"
using System;
using System.Text;
using System.Runtime.InteropServices;
namespace T {
  public class Win {
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    public static bool HasWindow(uint pid, string title) {
      bool found = false;
      EnumWindows(delegate(IntPtr h, IntPtr l) {
        uint p; GetWindowThreadProcessId(h, out p);
        if (p != pid || !IsWindowVisible(h)) return true;
        var sb = new StringBuilder(512);
        GetWindowTextW(h, sb, 512);
        if (sb.ToString().Contains(title)) { found = true; return false; }
        return true;
      }, IntPtr.Zero);
      return found;
    }
  }
}
"@
}

$times = @()
for ($i = 0; $i -lt $Runs; $i++) {
  $sw = [System.Diagnostics.Stopwatch]::StartNew()
  $p = Start-Process -FilePath $Exe -PassThru
  $found = $false
  while ($sw.ElapsedMilliseconds -lt 15000) {
    if ([T.Win]::HasWindow([uint32]$p.Id, "千奈资源管理喵")) { $found = $true; break }
    Start-Sleep -Milliseconds 30
  }
  $ms = $sw.ElapsedMilliseconds
  if ($found) { $times += $ms; Write-Output ("run " + ($i+1) + ": " + $ms + " ms") }
  else { Write-Output ("run " + ($i+1) + ": TIMEOUT") }
  try { $p.CloseMainWindow() | Out-Null } catch {}
  Start-Sleep -Milliseconds 500
  if (-not $p.HasExited) { try { $p.Kill() } catch {} }
  Start-Sleep -Milliseconds 400
}
if ($times.Count -gt 0) {
  $avg = ($times | Measure-Object -Average).Average
  $min = ($times | Measure-Object -Minimum).Minimum
  Write-Output ("平均 " + [int]$avg + " ms / 最快 " + $min + " ms")
}

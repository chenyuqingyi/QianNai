param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out,
  [string]$TargetName = "本地磁盘"
)

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

if (-not ("Input.Mouse" -as [type])) {
  Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
namespace Input {
  public class Mouse {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    public const uint RIGHTDOWN = 0x0008;
    public const uint RIGHTUP   = 0x0010;
    public const uint LEFTDOWN  = 0x0002;
    public const uint LEFTUP    = 0x0004;
    public static void RightClick(int x, int y) {
      SetCursorPos(x, y);
      System.Threading.Thread.Sleep(120);
      mouse_event(RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
      System.Threading.Thread.Sleep(60);
      mouse_event(RIGHTUP, 0, 0, 0, UIntPtr.Zero);
    }
    public static void LeftClick(int x, int y) {
      SetCursorPos(x, y);
      System.Threading.Thread.Sleep(120);
      mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
      System.Threading.Thread.Sleep(60);
      mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }
  }
}
"@
}

$proc = Start-Process -FilePath $Exe -PassThru
Start-Sleep -Seconds 3
$proc.Refresh()
if ($proc.HasExited) { Write-Output "process exited"; exit 1 }

# 用 UIA 找到目标按钮
$root = [System.Windows.Automation.AutomationElement]::RootElement
$pidCond = New-Object System.Windows.Automation.PropertyCondition(
  [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $proc.Id)
$win = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $pidCond)
if (-not $win) { Write-Output "window not found"; $proc.Kill(); exit 2 }

$btnCond = New-Object System.Windows.Automation.PropertyCondition(
  [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
  [System.Windows.Automation.ControlType]::Button)
$buttons = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $btnCond)
Write-Output "buttons found: $($buttons.Count)"

$target = $null
foreach ($b in $buttons) {
  $n = $b.Current.Name
  if ($n -and $n.Contains($TargetName)) { $target = $b; break }
}
if (-not $target) {
  Write-Output "target '$TargetName' not found; names:"
  foreach ($b in $buttons) { Write-Output ("  - " + $b.Current.Name) }
  $proc.Kill(); exit 3
}

$r = $target.Current.BoundingRectangle
$cx = [int]($r.X + $r.Width / 2)
$cy = [int]($r.Y + $r.Height / 2)
Write-Output ("target rect: {0},{1} {2}x{3} -> click {4},{5}" -f $r.X, $r.Y, $r.Width, $r.Height, $cx, $cy)

[void][Input.Mouse]::RightClick($cx, $cy)
Start-Sleep -Milliseconds 800

# 全屏截图
$bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
Add-Type -AssemblyName System.Windows.Forms
$bmp = New-Object System.Drawing.Bitmap ($bounds.Width), ($bounds.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($bounds.X, $bounds.Y, 0, 0, $bmp.Size)
$g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output "captured -> $Out"

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 600
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }

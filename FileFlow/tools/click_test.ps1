param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out,
  [Parameter(Mandatory=$true)][int]$X,
  [Parameter(Mandatory=$true)][int]$Y,
  [int]$Wait = 3000
)

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

if (-not ("Input.Mouse2" -as [type])) {
  Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
namespace Input {
  public class Mouse2 {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr e);
    public static void Click(int x, int y) {
      SetCursorPos(x, y);
      System.Threading.Thread.Sleep(150);
      mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
      System.Threading.Thread.Sleep(70);
      mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
    }
  }
}
"@
}

$proc = Start-Process -FilePath $Exe -PassThru
Start-Sleep -Milliseconds $Wait
if ($proc.HasExited) { Write-Output "exited"; exit 1 }

[void][Input.Mouse2]::Click($X, $Y)
Start-Sleep -Milliseconds 900

$b = [System.Windows.Forms.SystemInformation]::VirtualScreen
$bmp = New-Object System.Drawing.Bitmap ($b.Width), ($b.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($b.X, $b.Y, 0, 0, $bmp.Size)
$g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output "clicked ($X,$Y) -> $Out"

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 600
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }

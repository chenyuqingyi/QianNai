param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$Out,
  [int]$Wait = 3500
)
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

$proc = Start-Process -FilePath $Exe -PassThru
Start-Sleep -Milliseconds $Wait
if ($proc.HasExited) { Write-Output "exited early"; exit 1 }

$b = [System.Windows.Forms.SystemInformation]::VirtualScreen
$bmp = New-Object System.Drawing.Bitmap ($b.Width), ($b.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($b.X, $b.Y, 0, 0, $bmp.Size)
$g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output "captured -> $Out"

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 600
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }

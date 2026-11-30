param(
  [Parameter(Mandatory=$true)][string]$Exe,
  [Parameter(Mandatory=$true)][string]$DstDir,
  [Parameter(Mandatory=$true)][string]$ClipFile,
  [Parameter(Mandatory=$true)][string]$Out
)

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

# 把文件放进系统剪贴板（CF_HDROP），模拟“从资源管理器复制”
$files = [System.Collections.Specialized.StringCollection]::new()
$files.Add($ClipFile) | Out-Null
[System.Windows.Forms.Clipboard]::SetFileDropList($files)
Write-Output ("clipboard has files: " + [System.Windows.Forms.Clipboard]::ContainsFileDropList())

# 清空目标目录
if (Test-Path $DstDir) { Get-ChildItem $DstDir -Force | Remove-Item -Recurse -Force -Confirm:$false }
else { New-Item -ItemType Directory -Path $DstDir | Out-Null }

$env:FF_DEV_PASTE = "1"
$proc = Start-Process -FilePath $Exe -PassThru
Start-Sleep -Seconds 5

$items = Get-ChildItem $DstDir -Force
Write-Output ("pasted items: " + $items.Count)
$items | ForEach-Object { Write-Output ("  - " + $_.Name) }

$b = [System.Windows.Forms.SystemInformation]::VirtualScreen
$bmp = New-Object System.Drawing.Bitmap ($b.Width), ($b.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($b.X, $b.Y, 0, 0, $bmp.Size)
$g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()

try { $proc.CloseMainWindow() | Out-Null } catch {}
Start-Sleep -Milliseconds 600
if (-not $proc.HasExited) { try { $proc.Kill() } catch {} }
Write-Output "done"

# 把 AI 生成的猫猫图裁剪成应用图标（多尺寸 .ico）
# 用法: powershell -File make_cute_icon.ps1
param(
    [string]$Src = "c:\Users\24580\WorkBuddy\2026-11-04-17-44-33\FileFlow\assets\icon-kawaii-v6.jpg",
    [string]$Out = "c:\Users\24580\WorkBuddy\2026-11-04-17-44-33\FileFlow\assets\fileflow.ico"
)
Add-Type -AssemblyName System.Drawing

$srcImg = [System.Drawing.Image]::FromFile($Src)
try {
    # 画布 1920x1920，圆角方块约在 15%~85%；裁 18%~82% 保证完全在方块内部，
    # 同时避开右下角"AI生成"水印（y>1680）
    $size = [int]($srcImg.Width * 0.64)          # 1228 px
    $off  = [int]($srcImg.Width * 0.18)
    $rect = New-Object System.Drawing.Rectangle($off, $off, $size, $size)

    $sizes = @(256, 128, 64, 48, 32, 16)
    $pngs = @{}
    foreach ($s in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap($s, $s)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.DrawImage($srcImg, (New-Object System.Drawing.Rectangle(0, 0, $s, $s)), $rect, [System.Drawing.GraphicsUnit]::Pixel)
        $g.Dispose()
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngs[$s] = $ms.ToArray()
        $bmp.Dispose()
        Write-Output ("  size " + $s + " -> " + $pngs[$s].Length + " bytes")
    }
} finally { $srcImg.Dispose() }

# 写 ICO：PNG 数据条目（Vista+ 支持）。全部在内存拼好再一次写入，
# 规避 PS5.1 下 FileStream/BinaryWriter 构造偶发失败的问题。
$ms = New-Object System.IO.MemoryStream
$sw = New-Object System.IO.BinaryWriter -ArgumentList $ms   # 显式 -ArgumentList，避免 ctor 解析问题

$sw.Write([uint16]0); $sw.Write([uint16]1); $sw.Write([uint16]$sizes.Count)   # ICONDIR
$offset = 6 + 16 * $sizes.Count
foreach ($s in $sizes) {
    $data = $pngs[$s]
    $b = if ($s -ge 256) { [byte]0 } else { [byte]$s }
    $sw.Write([byte]$b); $sw.Write([byte]$b)          # 宽、高（256 记 0）
    $sw.Write([byte]0); $sw.Write([byte]0)            # 调色板数、保留
    $sw.Write([uint16]1); $sw.Write([uint16]32)       # 平面数、位深
    $sw.Write([uint32]$data.Length); $sw.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($s in $sizes) { $sw.Write($pngs[$s]) }
$sw.Flush()
[System.IO.File]::WriteAllBytes($Out, $ms.ToArray())
$sw.Dispose(); $ms.Dispose()

Write-Output ("icon written: " + $Out + " (" + (Get-Item $Out).Length + " bytes)")

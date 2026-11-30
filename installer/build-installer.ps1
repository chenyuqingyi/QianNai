param(
    [switch]$SkipPublish,
    [switch]$SkipSign
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

if (-not $SkipPublish) {
    Write-Host '正在发布 release...'
    dotnet publish (Join-Path $root 'FileFlow\FileFlow.csproj') -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=false -p:PublishReadyToRun=true -o (Join-Path $root 'release')
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（退出码 $LASTEXITCODE）" }
}

$exe = Join-Path $root 'release\FileFlow.exe'
if (-not (Test-Path $exe)) { throw "未找到发布产物：$exe" }

$cert = $null
if (-not $SkipSign) {
    $cert = Get-ChildItem 'Cert:\CurrentUser\My' -CodeSigningCert |
        Where-Object { $_.Subject -like 'CN=chenyuqingyi*' } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) { throw '未找到代码签名证书，可使用 -SkipSign 跳过签名。' }
}

function Sign-Artifact([string]$Path) {
    try {
        Set-AuthenticodeSignature -FilePath $Path -Certificate $cert -HashAlgorithm SHA256 `
            -TimestampServer 'http://timestamp.digicert.com' -ErrorAction Stop | Out-Null
    } catch {
        Write-Warning "时间戳服务不可用，改为不带时间戳签名：$($_.Exception.Message)"
        Set-AuthenticodeSignature -FilePath $Path -Certificate $cert -HashAlgorithm SHA256 -ErrorAction Stop | Out-Null
    }
    $verify = Get-AuthenticodeSignature -FilePath $Path
    # 不再把自签名证书装入系统信任存储，因此允许“签名有效但根不受信任”的状态；
    # 仍要求签名者证书与本机签名证书指纹一致，哈希不匹配等异常状态继续失败。
    $isTrusted = $verify.Status -eq 'Valid'
    $isSelfSignedOk = $verify.SignerCertificate -and
        $verify.SignerCertificate.Thumbprint -eq $cert.Thumbprint -and
        $verify.Status -in @('UnknownError', 'NotTrusted')
    if (-not ($isTrusted -or $isSelfSignedOk)) {
        throw "签名校验失败：$Path（$($verify.Status)）"
    }
    if ($isTrusted) { Write-Host "已签名（系统信任）：$Path" }
    else { Write-Host "已签名（自签名、未写入系统信任）：$Path" }
}

if ($cert) { Sign-Artifact $exe }

$candidates = @()
if ($env:ISCC_PATH) { $candidates += $env:ISCC_PATH }
$cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($cmd) { $candidates += $cmd.Source }
$candidates += (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
$candidates += 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
$candidates += 'C:\Program Files\Inno Setup 6\ISCC.exe'
$iscc = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw '未找到 ISCC.exe，请安装 Inno Setup 6，或设置 ISCC_PATH 环境变量。' }

& $iscc (Join-Path $PSScriptRoot 'FileFlow.iss')
if ($LASTEXITCODE -ne 0) { throw "安装包编译失败（退出码 $LASTEXITCODE）" }

$version = (Get-Item $exe).VersionInfo.FileVersion
$setup = Join-Path $root "dist\千奈资源管理喵-Setup-$version.exe"
if ($cert) { Sign-Artifact $setup }
Write-Host "安装包已生成：$setup"

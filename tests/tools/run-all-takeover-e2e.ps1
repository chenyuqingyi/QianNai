param(
    [string]$ReleaseExe = 'C:\Users\24580\WorkBuddy\2026-11-04-17-44-33\release\FileFlow.exe'
)

$ErrorActionPreference = 'Stop'
$statePath = Join-Path $env:APPDATA 'FileFlow\state.json'
$backup = [IO.File]::ReadAllText($statePath, [Text.Encoding]::UTF8)
$utf8 = New-Object System.Text.UTF8Encoding($false)
$ff = $null
$failed = 0

try {
    $obj = $backup | ConvertFrom-Json
    $obj | Add-Member -NotePropertyName TakeoverDialogs -NotePropertyValue $true -Force
    [IO.File]::WriteAllText($statePath, ($obj | ConvertTo-Json -Depth 30), $utf8)

    Get-Process FileFlow -ErrorAction SilentlyContinue | Stop-Process -Force
    $ff = Start-Process -FilePath $ReleaseExe -PassThru
    $deadline = (Get-Date).AddSeconds(25)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 300
        $ff.Refresh()
        if ($ff.MainWindowHandle -ne [IntPtr]::Zero) { break }
    }
    if ($ff.MainWindowHandle -eq [IntPtr]::Zero) { throw 'FileFlow main window not found' }
    "BATCH FileFlow pid=$($ff.Id) (single launch)"

    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'takeover-overwrite-e2e.ps1') `
        -ReleaseExe $ReleaseExe -TargetPid $ff.Id -SkipState
    "=== overwrite exit=$LASTEXITCODE ==="
    if ($LASTEXITCODE -ne 0) { $failed++ }

    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'takeover-multi-e2e.ps1') `
        -ReleaseExe $ReleaseExe -TargetPid $ff.Id -SkipState
    "=== multi exit=$LASTEXITCODE ==="
    if ($LASTEXITCODE -ne 0) { $failed++ }

    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'run-takeover-suite-1498.ps1') `
        -ReleaseExe $ReleaseExe -TargetPid $ff.Id
    "=== suite exit=$LASTEXITCODE ==="
    if ($LASTEXITCODE -ne 0) { $failed++ }
}
finally {
    Get-Process FileFlow -ErrorAction SilentlyContinue | Stop-Process -Force
    [IO.File]::WriteAllText($statePath, $backup, $utf8)
}

"BATCH failures=$failed"
if ($failed -gt 0) { exit 1 } else { exit 0 }

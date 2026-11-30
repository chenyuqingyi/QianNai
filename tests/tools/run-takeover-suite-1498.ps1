param(
    [string]$ReleaseExe = 'C:\Users\24580\WorkBuddy\2026-11-04-17-44-33\release\FileFlow.exe',
    [string[]]$Modes = @('confirm', 'cancel', 'closex', 'folder', 'save', 'saveext', 'types', 'custom', 'vanish'),
    [int]$TargetPid = 0
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$outDir = Join-Path $root 'tests\results\takeover-1498'
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

$statePath = Join-Path $env:APPDATA 'FileFlow\state.json'
$managed = ($TargetPid -le 0)
$backup = if ($managed) { [IO.File]::ReadAllText($statePath, [Text.Encoding]::UTF8) } else { $null }
$utf8 = New-Object System.Text.UTF8Encoding($false)
$ff = $null
$failed = 0

try {
    if ($managed) {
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
        "FileFlow pid=$($ff.Id)"
    }
    else {
        $ff = Get-Process -Id $TargetPid -ErrorAction Stop
        "FileFlow pid=$($ff.Id) (reused)"
    }

    Remove-Item 'C:\Users\Public\ff-save-test.txt' -ErrorAction SilentlyContinue
    Remove-Item 'C:\Users\Public\ff-noext.txt' -ErrorAction SilentlyContinue
    Remove-Item 'C:\Users\Public\ff-types-test.txt' -ErrorAction SilentlyContinue

    foreach ($mode in $Modes) {
        "=== $mode ==="
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'takeover-e2e.ps1') `
            -TargetPid $ff.Id -Mode $mode -OutDir $outDir
        "=== $mode exit=$LASTEXITCODE ==="
        if ($LASTEXITCODE -ne 0) { $failed++ }
        Start-Sleep -Milliseconds 800
    }
}
finally {
    if ($managed) {
        Get-Process FileFlow -ErrorAction SilentlyContinue | Stop-Process -Force
        [IO.File]::WriteAllText($statePath, $backup, $utf8)
    }
}

"SUITE failures=$failed"
if ($failed -gt 0) { exit 1 } else { exit 0 }

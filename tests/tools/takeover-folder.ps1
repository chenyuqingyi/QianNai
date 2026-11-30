param(
  [Parameter(Mandatory=$true)][string]$Dir,
  [Parameter(Mandatory=$true)][string]$Result,
  [Parameter(Mandatory=$true)][string]$Title
)
Add-Type -AssemblyName System.Windows.Forms
$d = New-Object System.Windows.Forms.FolderBrowserDialog
$d.Description = $Title
$d.SelectedPath = $Dir
$d.ShowNewFolderButton = $false
$r = $d.ShowDialog()
[IO.File]::WriteAllText($Result, "$r|$($d.SelectedPath)", (New-Object Text.UTF8Encoding($false)))

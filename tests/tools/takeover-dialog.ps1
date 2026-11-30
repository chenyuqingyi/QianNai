param(
  [Parameter(Mandatory=$true)][string]$Dir,
  [Parameter(Mandatory=$true)][string]$Result,
  [Parameter(Mandatory=$true)][string]$Title
)
Add-Type -AssemblyName System.Windows.Forms
$d = New-Object System.Windows.Forms.OpenFileDialog
$d.Title = $Title
$d.InitialDirectory = $Dir
$d.Filter = 'All files (*.*)|*.*'
$r = $d.ShowDialog()
[IO.File]::WriteAllText($Result, "$r|$($d.FileName)", (New-Object Text.UTF8Encoding($false)))

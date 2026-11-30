param(
  [Parameter(Mandatory=$true)][string]$Dir,
  [Parameter(Mandatory=$true)][string]$Result,
  [Parameter(Mandatory=$true)][string]$Title
)
Add-Type -AssemblyName System.Windows.Forms
$d = New-Object System.Windows.Forms.SaveFileDialog
$d.Title = $Title
$d.InitialDirectory = $Dir
$d.FileName = 'ff-test.txt'
$d.Filter = 'Text (*.txt)|*.txt|Images (*.png;*.jpg)|*.png;*.jpg|All files (*.*)|*.*'
$r = $d.ShowDialog()
[IO.File]::WriteAllText($Result, "$r|$($d.FileName)", (New-Object Text.UTF8Encoding($false)))

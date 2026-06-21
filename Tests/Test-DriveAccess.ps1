$drives = Get-WmiObject Win32_CDROMDrive
Write-Host "Found $($drives.Count) drive(s)"
Write-Host "Drive object type: $($drives.GetType().FullName)"
Write-Host "First drive type: $($drives[0].GetType().FullName)"
Write-Host "Drive letter property: '$($drives[0].Drive)'"
Write-Host "Drive letter via Get-Member:"
$drives[0] | Get-Member -Name Drive
Write-Host "`nAll properties:"
$drives[0] | Format-List *

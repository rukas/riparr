# Offline unit tests for the pure helpers: Get-DurationSeconds, ConvertTo-DiscDbImageUrl,
# and Get-ErrorHint.
. "$PSScriptRoot\_LoadRipperFunctions.ps1"

$script:failures = 0
function Assert-Equal($actual, $expected, $label) {
    if ($actual -eq $expected) { Write-Host "  PASS  $label" -ForegroundColor Green }
    else { Write-Host "  FAIL  $label  (expected '$expected', got '$actual')" -ForegroundColor Red; $script:failures++ }
}

Write-Host "Test-UnitHelpers" -ForegroundColor Cyan

# Get-DurationSeconds
Assert-Equal (Get-DurationSeconds "1:23:45") 5025 "duration H:MM:SS"
Assert-Equal (Get-DurationSeconds "01:30:00") 5400 "duration HH:MM:SS"
Assert-Equal (Get-DurationSeconds "45:30") 2730 "duration MM:SS"
Assert-Equal (Get-DurationSeconds "5430") 5430 "duration plain seconds"
Assert-Equal (Get-DurationSeconds "") $null "duration empty -> null"
Assert-Equal (Get-DurationSeconds "garbage") $null "duration invalid -> null"

# ConvertTo-DiscDbImageUrl
Assert-Equal (ConvertTo-DiscDbImageUrl "Movie/x-2019/cover.jpg") "https://thediscdb.com/images/Movie/x-2019/cover.jpg" "relative path resolved"
Assert-Equal (ConvertTo-DiscDbImageUrl "/Movie/x/cover.jpg") "https://thediscdb.com/images/Movie/x/cover.jpg" "leading slash trimmed"
Assert-Equal (ConvertTo-DiscDbImageUrl "https://m.media-amazon.com/i.jpg") "https://m.media-amazon.com/i.jpg" "absolute URL unchanged"
Assert-Equal (ConvertTo-DiscDbImageUrl "") $null "empty -> null"

# Get-ErrorHint
function New-ErrRecord($message) { try { throw $message } catch { return $_ } }
Assert-Equal ([bool](Get-ErrorHint (New-ErrRecord "Insufficient disk space on target drive."))) $true "hint for disk space"
Assert-Equal ([bool](Get-ErrorHint (New-ErrRecord "cannot access the file because it is being used by another process"))) $true "hint for file lock"
Assert-Equal ([bool](Get-ErrorHint (New-ErrRecord "MakeMKV ripping failed for title 1. Exit code: 5"))) $true "hint for makemkv failure"
Assert-Equal (Get-ErrorHint (New-ErrRecord "some unrelated error")) $null "no hint for unknown error"

if ($script:failures -gt 0) { Write-Host "`n$script:failures assertion(s) failed." -ForegroundColor Red; exit 1 }
Write-Host "`nAll assertions passed." -ForegroundColor Green

# Offline unit test for Parse-MakeMKVOutput: feeds a captured makemkvcon --robot info
# fixture (including an error MSG and a malformed line) and asserts the parsed result.
. "$PSScriptRoot\_LoadRipperFunctions.ps1"

$script:failures = 0
function Assert-Equal($actual, $expected, $label) {
    if ($actual -eq $expected) { Write-Host "  PASS  $label" -ForegroundColor Green }
    else { Write-Host "  FAIL  $label  (expected '$expected', got '$actual')" -ForegroundColor Red; $script:failures++ }
}

# Robot-format fixture: disc name, two titles, a 2xxx warning, and a junk line to ignore.
$fixture = @'
MSG:1005,0,1,"MakeMKV v1.17.7 started","%1 started","MakeMKV"
CINFO:1,6209,"Blu-ray disc"
CINFO:2,0,"ROCKETMAN"
TINFO:0,2,0,"Rocketman"
TINFO:0,8,0,"20"
TINFO:0,9,0,"1:55:00"
TINFO:0,10,0,"39.1 GB"
TINFO:0,11,0,"42000000000"
TINFO:0,16,0,"00800.mpls"
TINFO:0,30,0,"Rocketman - 20 chapters, 39.1 GB"
TINFO:0,33,0,"1,2,3,4"
TINFO:1,9,0,"0:02:00"
TINFO:1,16,0,"00801.mpls"
TINFO:1,10,0,"476.8 MB"
TINFO:1,11,0,"500000000"
this is a malformed line with no colon prefix and should be ignored
MSG:2024,0,2,"Hardware error reading disc","%1","x"
'@

Write-Host "Test-ParseMakeMKVOutput" -ForegroundColor Cyan
$info = Parse-MakeMKVOutput -Output $fixture

Assert-Equal $info.Name "ROCKETMAN" "disc name parsed"
Assert-Equal $info.Titles.Count 2 "two titles parsed"
Assert-Equal $info.Titles[0].Duration "1:55:00" "title 0 duration"
Assert-Equal $info.Titles[0].Size 42000000000 "title 0 size (bytes from code 11)"
Assert-Equal $info.Titles[0].DisplaySize "39.1 GB" "title 0 display size (code 10)"
Assert-Equal $info.Titles[0].SourceFile "00800.mpls" "title 0 source file"
Assert-Equal $info.Titles[0].Chapters 20 "title 0 chapters"
Assert-Equal $info.Titles[0].SegmentMap "1,2,3,4" "title 0 segment map"
Assert-Equal $info.Titles[1].SourceFile "00801.mpls" "title 1 source file"
Assert-Equal $info.Titles[1].Size 500000000 "title 1 size (bytes from code 11)"
Assert-Equal $info.Errors.Count 1 "one error captured"
Assert-Equal ($info.Errors[0] -like "2024 - *") $true "error code 2024 captured"

if ($script:failures -gt 0) { Write-Host "`n$script:failures assertion(s) failed." -ForegroundColor Red; exit 1 }
Write-Host "`nAll assertions passed." -ForegroundColor Green

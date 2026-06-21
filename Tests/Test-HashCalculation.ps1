# Test hash calculation directly

Write-Host "Testing disc hash calculation" -ForegroundColor Cyan

# Get all CD/DVD drives (force array)
$drives = @(Get-WmiObject Win32_CDROMDrive | Where-Object { $null -ne $_.Drive } | Sort-Object Drive)

Write-Host "`nFound $($drives.Count) CD/DVD drive(s):" -ForegroundColor Yellow
foreach ($drive in $drives) {
    Write-Host "  $($drive.Drive) - $($drive.Caption)" -ForegroundColor White
}

if ($drives.Count -eq 0) {
    Write-Host "`nNo drives found!" -ForegroundColor Red
    exit
}

$driveLetter = $drives[0].Drive
Write-Host "Drive letter extracted: '$driveLetter'" -ForegroundColor Magenta
Write-Host "`nUsing drive: $driveLetter" -ForegroundColor Green

# Check for Blu-ray structure
$bdmvPath = Join-Path $driveLetter "BDMV\STREAM"
Write-Host "`nChecking for Blu-ray at: $bdmvPath" -ForegroundColor Cyan

if (Test-Path $bdmvPath) {
    Write-Host "Found Blu-ray structure!" -ForegroundColor Green

    $m2tsFiles = Get-ChildItem -Path $bdmvPath -Filter "*.m2ts" -File | Sort-Object Name
    Write-Host "Found $($m2tsFiles.Count) .m2ts files" -ForegroundColor Yellow

    if ($m2tsFiles.Count -gt 0) {
        Write-Host "`nFirst few files:" -ForegroundColor Cyan
        $m2tsFiles | Select-Object -First 5 | ForEach-Object {
            $timestamp = [int64]($_.LastWriteTime.ToUniversalTime() - [datetime]"1970-01-01T00:00:00Z").TotalMilliseconds
            Write-Host "  $($_.Name) - $($_.Length) bytes - $timestamp ms" -ForegroundColor White
        }

        # Calculate hash using DiscDB algorithm (only file sizes)
        Write-Host "`nCalculating hash (using DiscDB algorithm - file sizes only)..." -ForegroundColor Cyan
        $sortedFiles = $m2tsFiles | Sort-Object Name

        $md5 = [System.Security.Cryptography.MD5]::Create()
        foreach ($file in $sortedFiles) {
            $sizeBytes = [System.BitConverter]::GetBytes([long]$file.Length)
            $outputBuffer = New-Object byte[] $sizeBytes.Length
            [void]$md5.TransformBlock($sizeBytes, 0, $sizeBytes.Length, $outputBuffer, 0)
        }
        [void]$md5.TransformFinalBlock(@(), 0, 0)
        $hash = [System.BitConverter]::ToString($md5.Hash).Replace("-", "")

        Write-Host "`nCalculated Hash: $hash" -ForegroundColor Green
        Write-Host "Expected Hash:   75B3CA0D188EF777CA1787EC50C323F0" -ForegroundColor Yellow

        if ($hash -eq "75B3CA0D188EF777CA1787EC50C323F0") {
            Write-Host "`nSUCCESS! Hash matches!" -ForegroundColor Green
        }
        else {
            Write-Host "`nHash doesn't match. This might be disc 2 (4K) or a different disc." -ForegroundColor Yellow
            Write-Host "Disc 2 Expected: FECAA770A90B627DBDFB7C5D92E2945C" -ForegroundColor Yellow
        }
    }
}
else {
    Write-Host "Blu-ray structure not found" -ForegroundColor Red

    # Check for DVD
    $videoTsPath = Join-Path $driveLetter "VIDEO_TS"
    Write-Host "`nChecking for DVD at: $videoTsPath" -ForegroundColor Cyan

    if (Test-Path $videoTsPath) {
        Write-Host "Found DVD structure!" -ForegroundColor Green
        $vobFiles = Get-ChildItem -Path $videoTsPath -Filter "*.VOB" -File | Sort-Object Name
        Write-Host "Found $($vobFiles.Count) .VOB files" -ForegroundColor Yellow
    }
    else {
        Write-Host "DVD structure not found" -ForegroundColor Red
    }
}

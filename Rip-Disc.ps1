<#
.SYNOPSIS
    Automated Blu-ray/DVD ripper using MakeMKV with DiscDB integration
.DESCRIPTION
    Rips physical media (DVD, Blu-ray, 4K UHD) using MakeMKV and organizes files
    based on DiscDB metadata. Automatically looks up release information by UPC/ASIN.
    Features robust logging to both console and file, and supports multi-disc workflows.
.PARAMETER UPC
    The Universal Product Code of the disc to rip
.PARAMETER OutputPath
    Base directory where ripped files will be stored (default: .\Output)
.PARAMETER MakeMKVPath
    Path to makemkvcon64.exe (default: C:\Program Files (x86)\MakeMKV\makemkvcon64.exe)
.PARAMETER DriveIndex
    The drive index to use (default: 0)
.PARAMETER MinLength
    Minimum title length in seconds to filter out menu clips (default: 120)
.PARAMETER MetadataOnly
    Only generate disc metadata files (disc_summary.txt and makemkv_output.txt) without ripping
.PARAMETER Eject
    Eject the disc after ripping (default: $true)
.PARAMETER MainFeature
    How to handle a main feature that appears on multiple discs at different resolutions
    (e.g. a 4K UHD + 1080p Blu-ray combo). 'Ask' (default) prompts once; 'HighestOnly'
    keeps only the highest-resolution copy (extras still ripped from every disc); 'Both'
    keeps every copy, tagged by resolution.
.PARAMETER Consolidate
    After ripping more than one disc, how to handle merging the per-disc output into a single
    Plex movie/show folder. 'Ask' (default) prompts; 'Yes' always consolidates; 'No' leaves the
    per-disc folders untouched.
.EXAMPLE
    .\Rip-Disc.ps1 -UPC "123456789012"
.EXAMPLE
    .\Rip-Disc.ps1 -UPC "123456789012" -MetadataOnly
#>

[Diagnostics.CodeAnalysis.SuppressMessageAttribute("PSUseApprovedVerbs", "")]
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$UPC,

    [Parameter(Mandatory = $false)]
    [string]$OutputPath = ".\Output",

    [Parameter(Mandatory = $false)]
    [string]$MakeMKVPath = "C:\Program Files (x86)\MakeMKV\makemkvcon64.exe",

    [Parameter(Mandatory = $false)]
    [int]$DriveIndex = 0,

    [Parameter(Mandatory = $false)]
    [int]$MinLength = 20,

    [Parameter(Mandatory = $false)]
    [switch]$MetadataOnly,

    [Parameter(Mandatory = $false)]
    [bool]$Eject = $true,

    [Parameter(Mandatory = $false)]
    [ValidateSet('Ask', 'HighestOnly', 'Both')]
    [string]$MainFeature = 'Ask',

    [Parameter(Mandatory = $false)]
    [ValidateSet('Ask', 'Yes', 'No')]
    [string]$Consolidate = 'Ask'
)

# ============================================================================
# Configuration
# ============================================================================

$DiscDBApiUrl = "https://thediscdb.com/graphql/"
# DiscDB stores image fields as relative paths (e.g. "Movie/title-2019/cover.jpg");
# the site serves them resized from /images/<path>. See TheDiscDb/web MediaImage.razor.
$DiscDBImageBaseUrl = "https://thediscdb.com/images/"
$WebUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36"
$WebTimeoutSec = 30
$ErrorActionPreference = "Stop"

$script:LogFilePath = Join-Path $PSScriptRoot "ripper.log"

# Append a session start separator
$sessionStart = "================================================================================`n" +
"SESSION STARTED: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')`n" +
"================================================================================"
$sessionStart | Out-File -FilePath $script:LogFilePath -Append -Encoding UTF8

# ============================================================================
# Helper Functions
# ============================================================================

function Write-Log {
    param(
        [string]$Message,
        [ValidateSet('Info', 'Warning', 'Error', 'Debug')]
        [string]$Level = 'Info'
    )

    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
    $logLine = "[$timestamp] [$Level] $Message"
    
    # Write to log file
    $logLine | Out-File -FilePath $script:LogFilePath -Append -Encoding UTF8

    # Console Output
    if ($Level -eq 'Debug') {
        Write-Debug $Message
    }
    else {
        $color = switch ($Level) {
            'Info' { 'Cyan' }
            'Warning' { 'Yellow' }
            'Error' { 'Red' }
        }
        Write-Host "[$timestamp] " -NoNewline
        Write-Host "[$Level] " -ForegroundColor $color -NoNewline
        Write-Host $Message
    }
}

function Get-ErrorHint {
    # Map a caught error to an actionable hint so the retry prompt can advise the user
    # instead of showing only a generic message.
    param([System.Management.Automation.ErrorRecord]$ErrorRecord)

    switch -Regex ("$($ErrorRecord.Exception.Message)") {
        'MakeMKV not found' { return "Set -MakeMKVPath to your makemkvcon64.exe." }
        'Insufficient disk space|not enough space' { return "Free up space on the output drive, then Retry." }
        'sharing violation|being used by another process|locked' { return "A file is locked (antivirus/indexer/cloud sync). Close it and Retry." }
        'timed out|timeout|remote name|unable to connect|network|could not be resolved' { return "Network/API problem. Check your connection, then Retry." }
        'MakeMKV (ripping )?failed|read disc|Exit code' { return "Disc/drive problem (dirty disc, copy protection, or drive). Clean the disc and Retry." }
        default { return $null }
    }
}

function Invoke-GraphQLQuery {
    param(
        [string]$Query,
        [hashtable]$Variables = @{}
    )

    $body = @{
        query     = $Query
        variables = $Variables
    } | ConvertTo-Json -Depth 10

    try {
        $response = Invoke-RestMethod -Uri $DiscDBApiUrl -Method Post -Body $body -ContentType "application/json"
        # GraphQL returns HTTP 200 even on query errors; surface them (data may be null/partial).
        # Callers null-guard the result and fall through to the next lookup tier.
        if ($response.errors) {
            $msgs = ($response.errors | ForEach-Object { $_.message }) -join '; '
            Write-Log "GraphQL returned errors: $msgs" -Level Warning
        }
        return $response
    }
    catch {
        Write-Log "GraphQL query failed: $_" -Level Error
        throw
    }
}

function ConvertTo-DiscDbImageUrl {
    param([string]$ImageRef)

    # DiscDB image fields are relative paths; resolve them against the /images/ host.
    # Absolute URLs (e.g. from Amazon) are returned unchanged.
    if ([string]::IsNullOrWhiteSpace($ImageRef)) { return $null }
    if ($ImageRef -match '^https?://') { return $ImageRef }
    return $DiscDBImageBaseUrl + $ImageRef.TrimStart('/')
}

function Get-AmazonPageContent {
    param([string]$Url)

    # Fetch with a timeout and detect bot/CAPTCHA walls so a blocked request fails loudly
    # instead of feeding an error page to the scraping regexes (which would "match nothing").
    $resp = Invoke-WebRequest -Uri $Url -UserAgent $WebUserAgent -UseBasicParsing -TimeoutSec $WebTimeoutSec
    if ($resp.StatusCode -ne 200) {
        throw "Amazon returned HTTP $($resp.StatusCode) for $Url"
    }
    if ($resp.Content -match 'Robot Check|Enter the characters you see below|To discuss automated access|api-services-support@amazon\.com') {
        throw "Amazon served a bot/CAPTCHA challenge (request blocked)"
    }
    return $resp.Content
}

function Get-AmazonMetadata {
    param([string]$UPC)

    Write-Log "Looking up metadata from Amazon for UPC: $UPC"

    try {
        # Step 1: Find ASIN
        $searchUrl = "https://www.amazon.com/s?k=$UPC"
        $content = Get-AmazonPageContent -Url $searchUrl

        # Check for no results
        if ($content -match 'No results for|did not match any products') {
            Write-Log "No results found on Amazon for UPC: $UPC" -Level Warning
            return $null
        }

        # Try to find the specific search result container first (more reliable)
        $asin = $null
        
        # Pattern 1: data-asin="..." in search results
        # We look for a div with data-asin, but heuristic: usually it should be near the top
        if ($content -match 'data-asin="([A-Z0-9]{10})"') {
            $asin = $matches[1]
        }
        
        # Pattern 2: Fallback to link matching if data-asin fails, but be careful
        if (-not $asin) {
            if ($content -match '/dp/([A-Z0-9]{10})') {
                $asin = $matches[1]
            }
            elseif ($content -match '/gp/product/([A-Z0-9]{10})') {
                $asin = $matches[1]
            }
        }

        if (-not $asin) {
            Write-Log "Could not find ASIN for UPC: $UPC" -Level Warning
            return $null
        }

        Write-Log "Found ASIN: $asin" -Level Info

        # Step 2: Get Product Page
        $productUrl = "https://www.amazon.com/dp/$asin"
        $content = Get-AmazonPageContent -Url $productUrl

        # Step 3: Scrape Metadata
        $metadata = @{
            ASIN        = $asin
            Title       = $null
            Year        = $null
            ReleaseDate = $null
            ImageUrl    = $null
            Format      = "Unknown Format"
        }

        # Title
        if ($content -match '<span id="productTitle"[^>]*>\s*(.+?)\s*</span>') {
            $rawTitle = $matches[1].Trim()
            
            # Extract Format
            if ($rawTitle -match '4K|UHD') { $metadata.Format = "4K UHD" }
            elseif ($rawTitle -match 'Blu-ray') { $metadata.Format = "Blu-ray" }
            elseif ($rawTitle -match 'DVD') { $metadata.Format = "DVD" }

            # Clean up title
            $title = $rawTitle
            $title = $title -replace '\[Blu-ray\]', ''
            $title = $title -replace '\[DVD\]', ''
            $title = $title -replace '\(4K UHD\)', ''
            $title = $title -replace '\(Blu-ray.*?\)', ''
            $title = $title -replace '\(Region.*?\)', ''
            $metadata.Title = $title.Trim()
        }
        elseif ($content -match '<title>(.*?)</title>') {
            $title = $matches[1].Split(':')[0].Trim() # Remove " : Amazon.com..."
            $metadata.Title = $title
        }

        # Year (Try to find in title first, e.g. "Movie Name (2024)")
        if ($metadata.Title -match '\((\d{4})\)') {
            $metadata.Year = [int]$matches[1]
        }
        
        # If year not in title, look for release date in product details
        if (-not $metadata.Year) {
            # Pattern: Release date... arbitrary chars ... <span>Month Day, Year
            # Use Singleline regex option (?s) to allow . to match newlines
            if ($content -match '(?s)Release date.*?<span>\s*([A-Za-z]+ \d{1,2}, \d{4})') {
                try {
                    $date = [datetime]::ParseExact($matches[1], "MMMM d, yyyy", $null)
                    $metadata.Year = $date.Year
                    $metadata.ReleaseDate = $date
                }
                catch {}
            }
        }

        # Fallback year
        if (-not $metadata.Year) {
            $metadata.Year = (Get-Date).Year
        }

        # Image
        # Look for landingImage
        if ($content -match '"large":"(https://[^"]+\.jpg)"') {
            $metadata.ImageUrl = $matches[1]
        }
        elseif ($content -match 'data-a-dynamic-image="{(.*?)}"') {
            # Extract first URL from JSON-like structure
            $jsonMap = $matches[1]
            if ($jsonMap -match '(https://[^"]+\.jpg)') {
                $metadata.ImageUrl = $matches[1]
            }
        }

        Write-Log "Found Amazon Metadata: $($metadata.Title) ($($metadata.Year))" -Level Info
        return $metadata
    }
    catch {
        Write-Log "Failed to lookup Amazon metadata: $_" -Level Warning
        return $null
    }
}

# Shared field selection for a media item + its matching release(s), discs and titles.
# Filters are passed as GraphQL *variables* (not interpolated) to prevent injection and
# to let Get-ReleaseFromDiscDB / Get-ReleaseByContentHash / the UPC lookup reuse one query.
# Mirrors DiscDB's own GetDiscDetailByContentHash selection (includes imageUrl for cover art).
$script:ReleaseQuery = @'
query GetRelease($mediaWhere: MediaItemFilterInput!, $releaseWhere: ReleaseFilterInput!) {
  mediaItems(first: 1, where: $mediaWhere) {
    nodes {
      id
      title
      year
      type
      plot
      imageUrl
      releases(where: $releaseWhere) {
        id
        slug
        title
        asin
        upc
        regionCode
        locale
        year
        releaseDate
        type
        fullTitle
        imageUrl
        backImageUrl
        discs(order: { index: ASC }) {
          id
          index
          name
          format
          contentHash
          titles(order: { index: ASC }) {
            id
            index
            comment
            sourceFile
            segmentMap
            duration
            size
            displaySize
            description
            itemType
            season
            episode
            hasItem
            item {
              title
              type
              description
              season
              episode
            }
            tracks {
              index
              name
              type
              resolution
              aspectRatio
              audioType
              languageCode
              language
              description
            }
          }
        }
      }
    }
  }
}
'@

function New-ReleaseResult {
    # Single shape for a resolved release regardless of where it came from, so consumers can
    # branch on .Source ('DiscDB' | 'Amazon' | 'Label') instead of duck-typing on .MediaItem.id.
    # MediaItem/Release are left as-is (rich JSON objects for DiscDB, hashtables for the others) —
    # only the wrapper is normalized.
    param(
        [ValidateSet('DiscDB', 'Amazon', 'Label')]
        [string]$Source,
        $MediaItem,
        $Release,
        [string]$ImageUrl
    )

    return @{
        Source    = $Source
        MediaItem = $MediaItem
        Release   = $Release
        ImageUrl  = $ImageUrl
    }
}

function Get-DiscDbReleaseByFilter {
    param(
        [hashtable]$MediaWhere,
        [hashtable]$ReleaseWhere,
        [string]$Description
    )

    $variables = @{
        mediaWhere   = $MediaWhere
        releaseWhere = $ReleaseWhere
    }

    $result = Invoke-GraphQLQuery -Query $script:ReleaseQuery -Variables $variables

    # Filter out $null so an error/empty response (where .nodes is null) reports "not found"
    # rather than yielding a single $null element (@($null).Count -eq 1).
    $nodes = @($result.data.mediaItems.nodes | Where-Object { $_ })
    if ($nodes.Count -eq 0) {
        Write-Log "No release found in DiscDB for $Description" -Level Warning
        return $null
    }

    $mediaItem = $nodes[0]
    $releases = @($mediaItem.releases | Where-Object { $_ })
    if ($releases.Count -eq 0) {
        Write-Log "Media item found but no matching release for $Description" -Level Warning
        return $null
    }

    $release = $releases[0]
    Write-Log "Found release: $($release.fullTitle)" -Level Info

    # Prefer the release-specific cover, fall back to the media item poster.
    $imageRef = if ($release.imageUrl) { $release.imageUrl } else { $mediaItem.imageUrl }

    return New-ReleaseResult -Source 'DiscDB' -MediaItem $mediaItem -Release $release `
        -ImageUrl (ConvertTo-DiscDbImageUrl $imageRef)
}

function Get-ReleaseFromDiscDB {
    param([string]$ASIN)

    Write-Log "Querying DiscDB for ASIN: $ASIN"
    return Get-DiscDbReleaseByFilter `
        -MediaWhere   @{ releases = @{ some = @{ asin = @{ eq = $ASIN } } } } `
        -ReleaseWhere @{ asin = @{ eq = $ASIN } } `
        -Description  "ASIN: $ASIN"
}

function Get-ReleaseByContentHash {
    param([string]$ContentHash)

    Write-Log "Querying DiscDB by content hash: $ContentHash"
    return Get-DiscDbReleaseByFilter `
        -MediaWhere   @{ releases = @{ some = @{ discs = @{ some = @{ contentHash = @{ eq = $ContentHash } } } } } } `
        -ReleaseWhere @{ discs = @{ some = @{ contentHash = @{ eq = $ContentHash } } } } `
        -Description  "content hash: $ContentHash"
}

function Get-MakeMKVDiscInfo {
    param([int]$DriveIndex)

    Write-Log "Getting disc information from drive $DriveIndex"

    if (-not (Test-Path $MakeMKVPath)) {
        throw "MakeMKV not found at: $MakeMKVPath"
    }

    $output = & $MakeMKVPath --minlength=$MinLength --robot info "disc:$DriveIndex" | Out-String

    if ($LASTEXITCODE -ne 0) {
        throw "MakeMKV failed to read disc. Exit code: $LASTEXITCODE"
    }

    return $output
}

function Eject-Disc {
    param([int]$DriveIndex)

    Write-Log "Ejecting disc from drive index $DriveIndex..."
    
    try {
        $allDrives = @(Get-CimInstance Win32_CDROMDrive | Where-Object { $null -ne $_.Drive } | Sort-Object Drive)
        if ($DriveIndex -ge $allDrives.Count) {
            Write-Log "Invalid drive index for ejection" -Level Warning
            return
        }

        $driveLetter = $allDrives[$DriveIndex].Drive
        $sa = New-Object -ComObject Shell.Application
        $sa.NameSpace(17).ParseName($driveLetter).InvokeVerb("Eject")
        Write-Log "Eject command sent to $driveLetter" -Level Info
    }
    catch {
        Write-Log "Failed to eject disc: $_" -Level Warning
    }
}

function Calculate-DiscHash {
    param(
        [array]$M2TSFiles
    )

    # Sort files by name (case-insensitive) - required by DiscDB
    $sortedFiles = $M2TSFiles | Sort-Object Name

    # Calculate MD5 hash using ONLY file sizes (matching DiscDB algorithm)
    # Based on TheDiscDb.Core.DiscHash.HashingExtensions.CalculateHash
    $md5 = [System.Security.Cryptography.MD5]::Create()

    foreach ($file in $sortedFiles) {
        # Convert file size (long/Int64) to byte array and transform into hash
        $sizeBytes = [System.BitConverter]::GetBytes([long]$file.Length)
        $outputBuffer = New-Object byte[] $sizeBytes.Length
        [void]$md5.TransformBlock($sizeBytes, 0, $sizeBytes.Length, $outputBuffer, 0)
    }

    # Finalize the hash
    [void]$md5.TransformFinalBlock(@(), 0, 0)

    if ($null -eq $md5.Hash) {
        throw "Unable to create disc hash"
    }

    $hash = [System.BitConverter]::ToString($md5.Hash).Replace("-", "")
    return $hash
}

function Get-DiscContentHash {
    param([int]$DriveIndex)

    Write-Log "Calculating disc content hash..." -Level Info

    # Get all CD/DVD drives (force array with @())
    $allDrives = @(Get-CimInstance Win32_CDROMDrive | Where-Object { $null -ne $_.Drive } | Sort-Object Drive)

    if ($allDrives.Count -eq 0) {
        Write-Log "No CD/DVD drives found" -Level Warning
        return $null
    }

    if ($DriveIndex -ge $allDrives.Count) {
        Write-Log "Drive index $DriveIndex not found (only $($allDrives.Count) drives available)" -Level Warning
        return $null
    }

    $drive = $allDrives[$DriveIndex]
    $driveLetter = $drive.Drive

    if (-not $driveLetter) {
        Write-Log "Could not determine drive letter for index $DriveIndex" -Level Warning
        return $null
    }

    Write-Log "Using drive: $driveLetter" -Level Info

    # Check for Blu-ray (BDMV/STREAM/*.m2ts)
    $bdmvPath = Join-Path $driveLetter "BDMV\STREAM"
    if (Test-Path $bdmvPath) {
        Write-Log "Detected Blu-ray disc structure" -Level Info
        $m2tsFiles = Get-ChildItem -Path $bdmvPath -Filter "*.m2ts" -File | Sort-Object Name
        if ($m2tsFiles.Count -gt 0) {
            Write-Log "Found $($m2tsFiles.Count) .m2ts files" -Level Info
            return Calculate-DiscHash -M2TSFiles $m2tsFiles
        }
    }

    # Check for DVD (VIDEO_TS/*.VOB)
    $videoTsPath = Join-Path $driveLetter "VIDEO_TS"
    if (Test-Path $videoTsPath) {
        Write-Log "Detected DVD disc structure" -Level Info
        $vobFiles = Get-ChildItem -Path $videoTsPath -Filter "*.VOB" -File | Sort-Object Name
        if ($vobFiles.Count -gt 0) {
            Write-Log "Found $($vobFiles.Count) .VOB files" -Level Info
            return Calculate-DiscHash -M2TSFiles $vobFiles
        }
    }

    Write-Log "Could not detect disc structure for hash calculation" -Level Warning
    return $null
}

function Parse-MakeMKVOutput {
    param([string]$Output)

    $lines = $Output -split "`n"
    $discInfo = @{
        Name        = ""
        Type        = ""
        ContentHash = ""
        Titles      = @()
        Errors      = @()
    }

    $seenErrors = @{}

    foreach ($line in $lines) {
        $line = $line.Trim()

        # MSG Parsing for Errors
        # Format: MSG:Code,Flags,Count,"Message","Format","Params"...
        if ($line -match '^MSG:(\d+),\d+,\d+,"([^"]*)"') {
            $code = [int]$matches[1]
            $msg = $matches[2]
            
            # Treat Codes 2000-4999 (excluding some infos?) as potential issues
            # 2xxx: Hardware/OS
            # 3xxx: Content/AACS
            # 4xxx: Application?
            if ($code -ge 2000 -and $code -lt 5000) {
                if (-not $seenErrors.ContainsKey($msg)) {
                    Write-Log "MakeMKV message ($code): $msg" -Level Warning
                    $seenErrors[$msg] = $true
                    $discInfo.Errors += "$code - $msg"
                }
            }
        }

        # Generic TINFO check to ensure Title object exists
        if ($line -match '^TINFO:(\d+),') {
            $tIndex = [int]$matches[1]
            while ($discInfo.Titles.Count -le $tIndex) {
                $discInfo.Titles += @{
                    Index       = $discInfo.Titles.Count
                    Name        = ""
                    Duration    = ""
                    Size        = 0
                    DisplaySize = ""
                    Chapters    = 0
                    SourceFile  = ""
                    SegmentMap  = ""
                }
            }
        }

        # CINFO:2,0,"Disc_Name"
        if ($line -match '^CINFO:2,0,"(.+)"') {
            $discInfo.Name = $matches[1]
        }

        # TINFO:0,2,0,"Title_Name"
        if ($line -match '^TINFO:(\d+),2,0,"(.+)"') {
            $titleIndex = [int]$matches[1]
            $titleName = $matches[2]
            $discInfo.Titles[$titleIndex].Name = $titleName
        }

        # TINFO:0,9,0,"Duration"
        if ($line -match '^TINFO:(\d+),9,0,"(.+)"') {
            $titleIndex = [int]$matches[1]
            $discInfo.Titles[$titleIndex].Duration = $matches[2]
        }

        # TINFO code 11 = size in bytes (e.g. "70584127488"). NOTE: code 10 is the
        # human-readable string ("65.7 GB"), so it must NOT be used as the byte count.
        if ($line -match '^TINFO:(\d+),11,0,"(\d+)"') {
            $titleIndex = [int]$matches[1]
            $discInfo.Titles[$titleIndex].Size = [long]$matches[2]
        }

        # TINFO:0,10,0,"65.7 GB" (human-readable display size)
        if ($line -match '^TINFO:(\d+),10,0,"(.+)"') {
            $titleIndex = [int]$matches[1]
            $discInfo.Titles[$titleIndex].DisplaySize = $matches[2]
        }

        # TINFO:0,8,0,"Chapters"
        if ($line -match '^TINFO:(\d+),8,0,"(\d+)"') {
            $titleIndex = [int]$matches[1]
            $discInfo.Titles[$titleIndex].Chapters = [int]$matches[2]
        }

        # TINFO:0,16,0,"SourceFileName" (actual source file like 00001.mpls)
        if ($line -match '^TINFO:(\d+),16,0,"(.+)"') {
            $titleIndex = [int]$matches[1]
            $discInfo.Titles[$titleIndex].SourceFile = $matches[2]
        }

        # TINFO:0,30,0,"SourceDescription" (description like "Movie - 20 chapters, 34.6 GB")
        if ($line -match '^TINFO:(\d+),30,0,"(.+)"') {
            $titleIndex = [int]$matches[1]
            $discInfo.Titles[$titleIndex].SourceDescription = $matches[2]
        }

        # TINFO:0,33,0,"SegmentMap"
        if ($line -match '^TINFO:(\d+),33,0,"(.+)"') {
            $titleIndex = [int]$matches[1]
            $discInfo.Titles[$titleIndex].SegmentMap = $matches[2]
        }
    }



    foreach ($t in $discInfo.Titles) {
        if ($t) {
            Write-Log "MakeMKV found Title $($t.Index): $($t.Duration) ($($t.Size) bytes)" -Level Debug
        }
    }

    return $discInfo
}

function New-OutputDirectory {
    param(
        [string]$BasePath,
        [string]$MediaName,
        [string]$ReleaseName,
        [int]$DiscIndex
    )

    # Structure: BasePath/MediaName/ReleaseName/Disc_X
    $mediaPath = Join-Path $BasePath $MediaName
    $releasePath = Join-Path $mediaPath $ReleaseName
    $discPath = Join-Path $releasePath "Disc_$DiscIndex"

    New-Item -ItemType Directory -Path $discPath -Force | Out-Null

    return $discPath
}

function Save-DiscSummary {
    param(
        [string]$Path,
        [string]$MakeMKVOutput,
        [object]$ParsedInfo
    )

    $summaryPath = Join-Path $Path "disc_summary.txt"
    $makemkvPath = Join-Path $Path "makemkv_output.txt"

    # Save raw MakeMKV output
    $MakeMKVOutput | Out-File -FilePath $makemkvPath -Encoding UTF8

    # Create human-readable summary
    $summary = @"
Disc Summary
============
Name: $($ParsedInfo.Name)
Titles: $($ParsedInfo.Titles.Count)

Titles:
"@

    foreach ($title in $ParsedInfo.Titles) {
        # Use SourceDescription for display if available, otherwise use SourceFile
        $sourceDisplay = if ($title.SourceDescription) { $title.SourceDescription } else { $title.SourceFile }

        $summary += @"

  Title $($title.Index):
    Name: $($title.Name)
    Duration: $($title.Duration)
    Size: $([math]::Round($title.Size / 1GB, 2)) GB
    Chapters: $($title.Chapters)
    Source File: $($title.SourceFile)
    Source: $sourceDisplay
    Segments: $($title.SegmentMap)
"@
    }

    $summary | Out-File -FilePath $summaryPath -Encoding UTF8
    Write-Log "Disc summary saved to: $summaryPath" -Level Info
}

function Test-DiskSpace {
    param(
        [string]$Path,
        [long]$RequiredBytes
    )

    # Get drive information for the target path
    $driveInfo = Get-PSDrive | Where-Object { $Path.StartsWith($_.Root) } | Sort-Object Root -Descending | Select-Object -First 1

    if (-not $driveInfo) {
        # Fallback to checking volume of the path anchor if PSDrive fails (e.g. UNC paths sometimes tricky)
        # But for local paths standard Get-PSDrive works. 
        Write-Log "Could not determine drive info for path $Path. Skipping disk space check." -Level Warning
        return $true
    }

    $freeSpace = $driveInfo.Free
    
    # Add 5% buffer to required space
    $buffer = [math]::Round($RequiredBytes * 0.05)
    $totalRequired = $RequiredBytes + $buffer
    
    $freeGB = [math]::Round($freeSpace / 1GB, 2)
    $reqGB = [math]::Round($totalRequired / 1GB, 2)

    Write-Log "Disk Space: Free=$freeGB GB, Required=$reqGB GB (including buffer)" -Level Info

    if ($freeSpace -lt $totalRequired) {
        return $false
    }
    return $true
}

function Get-OutputFileName {
    param(
        [object]$Release,
        [object]$Title,
        [int]$TitleIndex,
        [string]$Edition = ""
    )

    $mediaItem = $Release.MediaItem
    $releaseInfo = $Release.Release

    # Determine if this is a TV show or movie
    $isTV = $mediaItem.type -eq "TV" -or $mediaItem.type -eq "Series"

    # Map DiscDB itemType to Plex extra types
    $extraTypeMap = @{
        "Extra"        = "other"
        "DeletedScene" = "deleted"
        "Trailer"      = "trailer"
    }

    if ($Title.hasItem -and $Title.item) {
        # Has specific item mapping from DiscDB
        $itemItemType = $Title.item.type

        if ($isTV -and $Title.item.season -and $Title.item.episode) {
            # TV Show: ShowName S01E01 EpisodeTitle
            $season = $Title.item.season.ToString().PadLeft(2, '0')
            $episode = $Title.item.episode.ToString().PadLeft(2, '0')
            $showName = $mediaItem.title -replace '[\\/:*?"<>|]', ' ' -replace '\s+', ' '
            $itemTitle = $Title.item.title -replace '[\\/:*?"<>|]', ' ' -replace '\s+', ' '
            return "${showName} S${season}E${episode} ${itemTitle}"
        }
        elseif ($itemItemType -eq "MainMovie" -or $itemItemType -eq "episode") {
            # Main movie feature or episode (item.type is "Movie" or "Episode")
            $movieName = $mediaItem.title -replace '[\\/:*?"<>|]', ' ' -replace '\s+', ' '
            $year = $mediaItem.year

            # Add edition if specified (for multiple versions of main feature)
            if ($Edition) {
                $editionTag = "{edition-$Edition}"
                return "${movieName} ($year) ${editionTag}"
            }
            else {
                return "${movieName} ($year)"
            }
        }
        else {
            # Movie Extra: Descriptive Name-extra_type (Plex inline format)
            # Keep spaces in descriptive name, only remove invalid filesystem chars
            $itemTitle = $Title.item.title -replace '[\\/:*?"<>|]', ' ' -replace '\s+', ' '

            # Map itemType to Plex extra type, use "other" as fallback
            if ($itemItemType -and $extraTypeMap.ContainsKey($itemItemType)) {
                $extraType = $extraTypeMap[$itemItemType]
            }
            else {
                $extraType = "other"
            }

            return "${itemTitle}-${extraType}"
        }
    }
    else {
        # No specific mapping, use generic naming
        $mediaName = $mediaItem.title -replace '[\\/:*?"<>|]', ' ' -replace '\s+', ' '

        if ($isTV) {
            return "${mediaName} Title $($TitleIndex.ToString('00'))"
        }
        else {
            $year = $mediaItem.year
            return "${mediaName} ($year) Title $($TitleIndex.ToString('00'))"
        }
    }
}

function Wait-FileUnlock {
    # Poll until the file can be opened with no sharing (i.e. no other process holds a
    # handle), so Rename-Item doesn't hit a sharing violation from AV/indexer/cloud-sync.
    param(
        [string]$Path,
        [int]$Attempts = 10,
        [int]$DelayMs = 500
    )

    for ($i = 1; $i -le $Attempts; $i++) {
        try {
            $fs = [System.IO.File]::Open($Path, 'Open', 'ReadWrite', 'None')
            $fs.Close(); $fs.Dispose()
            return $true
        }
        catch {
            Start-Sleep -Milliseconds $DelayMs
        }
    }
    return $false
}

function Invoke-MakeMKVRip {
    param(
        [int]$DriveIndex,
        [int]$TitleIndex,
        [string]$OutputPath,
        [string]$OutputFileName,
        [string]$SourceFile = ""
    )

    if ($SourceFile) {
        Write-Log "Ripping title $TitleIndex (source: $SourceFile) to: $OutputPath\$OutputFileName.mkv"
    }
    else {
        Write-Log "Ripping title $TitleIndex to: $OutputPath\$OutputFileName.mkv"
    }

    $makemkvArgs = @(
        "--minlength=$MinLength"
        "--progress=-same"
        "mkv"
        "disc:$DriveIndex"
        $TitleIndex
        $OutputPath
    )

    & $MakeMKVPath $makemkvArgs

    if ($LASTEXITCODE -ne 0) {
        throw "MakeMKV ripping failed for title $TitleIndex. Exit code: $LASTEXITCODE"
    }

    # MakeMKV creates files as title00.mkv, title01.mkv, etc.
    # Add a retry loop to handle potential filesystem latency
    $mkvFile = $null
    for ($i = 1; $i -le 5; $i++) {
        if (-not (Test-Path $OutputPath)) {
            Write-Log "Output directory checked ($OutputPath) - DOES NOT EXIST!" -Level Error
        }
        
        $mkvFile = Get-ChildItem -Path $OutputPath -Filter "*.mkv" -Force |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
        
        if ($mkvFile) { break }
        
        Write-Log "Output file not found yet. Waiting for filesystem (Attempt $i/5)..." -Level Debug
        Start-Sleep -Seconds 2
    }
    
    if ($mkvFile) {
        # Check if the file is locked or zero bytes (sanity check)
        if ($mkvFile.Length -eq 0) {
            Write-Log "Found output file but it is 0 bytes." -Level Warning
        }
        $newPath = Join-Path $OutputPath "$OutputFileName.mkv"
        if (Test-Path $newPath) {
            Write-Log "File already exists: $newPath. Skipping rename." -Level Warning
        }
        else {
            if (-not (Wait-FileUnlock -Path $mkvFile.FullName)) {
                Write-Log "Output file still locked after waiting; attempting rename anyway." -Level Warning
            }
            Rename-Item -Path $mkvFile.FullName -NewName "$OutputFileName.mkv" -Force
            if (-not (Test-Path $newPath)) {
                throw "Failed to rename file to $newPath"
            }
            Write-Log "Renamed to: $OutputFileName.mkv" -Level Info
        }
    }
    else {
        # Check if the expected file was created directly
        $targetPath = Join-Path $OutputPath "$OutputFileName.mkv"
        if (Test-Path $targetPath) {
            Write-Log "Target file '$OutputFileName.mkv' already exists. Assuming MakeMKV output it there directly or previous run succeeded." -Level Warning
            return
        }

        # Debugging: List files in the output directory
        $files = Get-ChildItem -Path $OutputPath | Select-Object Name, Length, LastWriteTime | Out-String
        throw "Rip apparently finished but no output file found in $OutputPath. MakeMKV exit code was 0.`nFiles in directory:`n$files"
    }
}

function Export-TitleMapping {
    param(
        [string]$Path,
        [object]$Mapping
    )

    Write-Log "Exporting title mapping to CSV" -Level Info

    $csvPath = Join-Path $Path "title_mapping.csv"
    
    # Create CSV data
    $csvData = @()
    foreach ($title in $Mapping.Titles) {
        $csvData += [PSCustomObject]@{
            TitleIndex     = $title.Index
            SourceFile     = $title.SourceFile
            OutputFileName = "$($title.FileName).mkv"
        }
    }

    # Export to CSV
    $csvData | Export-Csv -Path $csvPath -NoTypeInformation -Encoding UTF8

    Write-Log "Title mapping CSV saved to: $csvPath" -Level Info
}

function Show-ReleaseDebugInfo {
    param([object]$Release)

    if (-not $Release) { return }

    Write-Host ""
    Write-Host "--- DiscDB API Release Debug Info ---" -ForegroundColor Magenta
    Write-Host "Title: $($Release.fullTitle)" -ForegroundColor Magenta
    Write-Host "ASIN:  $($Release.asin)" -ForegroundColor Magenta
    
    if ($Release.discs) {
        foreach ($d in $Release.discs) {
            Write-Host "  Disc Index: $($d.index)" -ForegroundColor Yellow
            if ($d.titles) {

                foreach ($t in $d.titles) {
                    if ($t.hasItem) {
                        $typeStr = if ($t.itemType) { $t.itemType } else { "Unknown" }
                        if ($t.item -and $t.item.type) { $typeStr += " ($($t.item.type))" }
                        
                        Write-Host "    Title Index: $($t.index)" -ForegroundColor Cyan
                        Write-Host "      Source File: $(if ($t.sourceFile) { $t.sourceFile } else { 'N/A' })" -ForegroundColor Gray
                        Write-Host "      Description: $(if ($t.description) { $t.description } else { $t.comment })" -ForegroundColor Gray
                        Write-Host "      Type:        $typeStr" -ForegroundColor Gray
                        Write-Host "      Size:        $($t.displaySize)" -ForegroundColor Gray
                    }
                }
            }
            else {
                Write-Host "    (No titles mapped)" -ForegroundColor DarkGray
            }
        }
    }
    Write-Host "-------------------------------------" -ForegroundColor Magenta
    Write-Host ""
}


function Get-DiscFormatFromDrive {
    # Probe the mounted disc structure to guess the format when Amazon didn't report one.
    param([int]$DriveIndex)

    try {
        $allDrives = @(Get-CimInstance Win32_CDROMDrive | Where-Object { $null -ne $_.Drive } | Sort-Object Drive)
        if ($DriveIndex -lt $allDrives.Count) {
            $driveLetter = $allDrives[$DriveIndex].Drive
            if (Test-Path (Join-Path $driveLetter "BDMV")) { return "Blu-ray" }
            elseif (Test-Path (Join-Path $driveLetter "VIDEO_TS")) { return "DVD" }
        }
    }
    catch {
        Write-Log "Failed to detect disc structure for format fallback: $_" -Level Warning
    }
    return "Unknown Format"
}

function New-AmazonRelease {
    # Build a synthetic release from scraped Amazon metadata (used when DiscDB has no entry).
    param([object]$AmazonMeta, [string]$UPC, [int]$DriveIndex)

    $format = $AmazonMeta.Format
    if ($format -eq "Unknown Format") {
        $format = Get-DiscFormatFromDrive -DriveIndex $DriveIndex
    }

    $releaseTitle = if ($format -ne "Unknown Format") {
        $simpleFormat = switch -Regex ($format) {
            '4K|UHD' { '4k' }
            'Blu-ray' { 'blu-ray' }
            'DVD' { 'dvd' }
            Default { 'unknown' }
        }
        "$($AmazonMeta.Year)-$simpleFormat"
    }
    else {
        "$($AmazonMeta.Title)"
    }

    return New-ReleaseResult -Source 'Amazon' -ImageUrl $AmazonMeta.ImageUrl -MediaItem @{
        title = $AmazonMeta.Title
        year  = $AmazonMeta.Year
        type  = "Movie"
    } -Release @{
        fullTitle   = $releaseTitle
        asin        = $AmazonMeta.ASIN
        upc         = $UPC
        releaseDate = $AmazonMeta.ReleaseDate
        discs       = @()
    }
}

function New-LabelRelease {
    # Last-resort release built from the disc's internal volume label.
    param([object]$DiscInfo)

    if (-not $DiscInfo.Name) { return $null }
    return New-ReleaseResult -Source 'Label' -MediaItem @{
        title = $DiscInfo.Name
        year  = (Get-Date).Year
        type  = "Movie"
    } -Release @{
        fullTitle = $DiscInfo.Name + " (Label)"
        asin      = "LABEL-$($DiscInfo.Name)"
        discs     = @()
    }
}

function Get-ReleaseByUpc {
    # DiscDB lookup by UPC, in one round-trip to the full release. Returns $null on miss/error.
    param([string]$UPC)

    try {
        return Get-DiscDbReleaseByFilter `
            -MediaWhere   @{ releases = @{ some = @{ upc = @{ eq = $UPC } } } } `
            -ReleaseWhere @{ upc = @{ eq = $UPC } } `
            -Description  "UPC: $UPC"
    }
    catch {
        Write-Log "DiscDB lookup failed: $_" -Level Warning
        return $null
    }
}

function Get-ReleaseFromAmazon {
    # Amazon tier: scrape metadata, bridge to a DiscDB entry via the found ASIN if possible,
    # otherwise return a synthetic release built from the Amazon data. $null if Amazon has nothing.
    param([string]$UPC, [int]$DriveIndex)

    $amazonMeta = Get-AmazonMetadata -UPC $UPC
    if (-not $amazonMeta) { return $null }

    Write-Log "Using Amazon Metadata" -Level Info

    try {
        $releaseData = Get-ReleaseFromDiscDB -ASIN $amazonMeta.ASIN
        if ($releaseData) {
            Write-Log "Found match in DiscDB using Amazon ASIN!" -Level Info
            # Prefer DiscDB's cover; only fall back to the Amazon image if DiscDB has none.
            if (-not $releaseData.ImageUrl) { $releaseData.ImageUrl = $amazonMeta.ImageUrl }
            Show-ReleaseDebugInfo -Release $releaseData.Release
            return $releaseData
        }
    }
    catch {
        Write-Log "No match in DiscDB for Amazon ASIN." -Level Info
    }

    return New-AmazonRelease -AmazonMeta $amazonMeta -UPC $UPC -DriveIndex $DriveIndex
}

function Get-ReleaseInfo {
    # Prioritized waterfall: content hash -> DiscDB-by-UPC -> Amazon (bridge or synthetic) -> label.
    param(
        [string]$UPC,
        [string]$ASIN,
        [object]$DiscInfo,
        [int]$DriveIndex
    )

    Write-Log "Looking up release information..." -Level Info

    # 1. Content hash (most reliable)
    if ($DiscInfo.ContentHash) {
        Write-Log "Attempting lookup by content hash..." -Level Info
        $releaseData = Get-ReleaseByContentHash -ContentHash $DiscInfo.ContentHash
        if ($releaseData) {
            Show-ReleaseDebugInfo -Release $releaseData.Release
            return $releaseData
        }
    }

    # 2. DiscDB by UPC
    Write-Log "Content hash lookup failed or no hash available, trying UPC lookup..." -Level Info
    $releaseData = Get-ReleaseByUpc -UPC $UPC
    if ($releaseData) {
        Show-ReleaseDebugInfo -Release $releaseData.Release
        return $releaseData
    }

    # 3. Amazon (bridges back to DiscDB by ASIN, else a synthetic release)
    $releaseData = Get-ReleaseFromAmazon -UPC $UPC -DriveIndex $DriveIndex
    if ($releaseData) { return $releaseData }

    # 4. Disc label
    Write-Log "Amazon lookup failed. Fallback to Disc Label." -Level Warning
    $releaseData = New-LabelRelease -DiscInfo $DiscInfo
    if ($releaseData) { return $releaseData }

    Write-Log "No Disc Label found. Cannot determine media name." -Level Error
    return $null
}

function Get-DurationSeconds {
    param([string]$Duration)

    if ([string]::IsNullOrWhiteSpace($Duration)) { return $null }
    $d = $Duration.Trim()

    # Plain seconds (e.g. "5430")
    if ($d -match '^\d+$') { return [int]$d }

    # H:MM:SS or HH:MM:SS(.fff)
    if ($d -match '^(\d+):(\d{1,2}):(\d{1,2})(?:\.\d+)?$') {
        return ([int]$matches[1] * 3600) + ([int]$matches[2] * 60) + [int]$matches[3]
    }

    # MM:SS
    if ($d -match '^(\d{1,2}):(\d{1,2})(?:\.\d+)?$') {
        return ([int]$matches[1] * 60) + [int]$matches[2]
    }

    return $null
}

function Find-LocalTitleMatch {
    # Tiered matcher: SourceFile -> SegmentMap -> Duration (tight) -> Index (with source-file
    # sanity check). Returns @{ Title = <local title>; Tier = <name> } or $null. $Claimed is a
    # HashSet[int] of already-assigned local indices so a title isn't matched twice.
    param($DbTitle, $LocalTitles, $Claimed, [int]$DurationToleranceSec)

    $available = $LocalTitles | Where-Object { -not $Claimed.Contains([int]$_.Index) }

    # Tier 1: SourceFile (full path or leaf name)
    if ($DbTitle.sourceFile) {
        $dbSrc = $DbTitle.sourceFile.Trim()
        $dbSrcLeaf = Split-Path -Leaf $dbSrc
        $hit = $available | Where-Object {
            if (-not $_.SourceFile) { return $false }
            $tSrc = $_.SourceFile.Trim()
            $tSrcLeaf = Split-Path -Leaf $tSrc
            ($tSrc -eq $dbSrc) -or ($tSrcLeaf -eq $dbSrcLeaf)
        } | Select-Object -First 1
        if ($hit) { return @{ Title = $hit; Tier = "SourceFile" } }
    }

    # Tier 2: SegmentMap (exact). Robust against re-presses that renumber playlists.
    if ($DbTitle.segmentMap) {
        $dbSeg = $DbTitle.segmentMap.Trim()
        $hit = $available | Where-Object {
            $_.SegmentMap -and $_.SegmentMap.Trim() -eq $dbSeg
        } | Select-Object -First 1
        if ($hit) { return @{ Title = $hit; Tier = "SegmentMap" } }
    }

    # Tier 3: Duration within tolerance. Pick the closest match.
    $dbDur = Get-DurationSeconds $DbTitle.duration
    if ($null -ne $dbDur) {
        $best = $null
        $bestDelta = [int]::MaxValue
        foreach ($lt in $available) {
            $ltDur = Get-DurationSeconds $lt.Duration
            if ($null -eq $ltDur) { continue }
            $delta = [Math]::Abs($ltDur - $dbDur)
            if ($delta -le $DurationToleranceSec -and $delta -lt $bestDelta) {
                $best = $lt
                $bestDelta = $delta
            }
        }
        if ($best) { return @{ Title = $best; Tier = "Duration (delta ${bestDelta}s)" } }
    }

    # Tier 4: Index, but reject if DB and local both have SourceFile and they disagree.
    $candidate = $available | Where-Object { $_.Index -eq $DbTitle.index } | Select-Object -First 1
    if ($candidate) {
        if ($DbTitle.sourceFile -and $candidate.SourceFile) {
            $dbSrc = $DbTitle.sourceFile.Trim()
            $dbSrcLeaf = Split-Path -Leaf $dbSrc
            $localSrc = $candidate.SourceFile.Trim()
            $localSrcLeaf = Split-Path -Leaf $localSrc
            if ($dbSrc -ne $localSrc -and $dbSrcLeaf -ne $localSrcLeaf) {
                return $null
            }
        }
        return @{ Title = $candidate; Tier = "Index" }
    }

    return $null
}

function New-MappedTitle {
    # Build one mapped-title entry: resolve the edition tag (for discs with multiple
    # main-feature editions) and the output filename, then return the mapping hashtable.
    param(
        [object]$ReleaseData,
        [object]$DbTitle,
        [object]$LocalTitle,
        [bool]$HasMultipleEditions,
        [string]$ResolutionEdition = ""
    )

    $edition = ""
    if ($HasMultipleEditions -and -not $DbTitle.itemType) {
        if ($DbTitle.description) { $edition = $DbTitle.description }
        elseif ($DbTitle.comment) { $edition = $DbTitle.comment }
        else { $edition = "Edition_DB$($DbTitle.id)" }
        $edition = $edition -replace '[\\/:*?"<>|]', '_' -replace '\s', '_'
    }
    elseif ($ResolutionEdition -and $DbTitle.itemType -eq 'MainMovie') {
        # Keeping both resolutions: tag the main feature so 4K/1080p copies don't collide.
        $edition = $ResolutionEdition
    }

    $fileName = Get-OutputFileName -Release $ReleaseData -Title $DbTitle -TitleIndex $LocalTitle.Index -Edition $edition

    return @{
        Index       = $LocalTitle.Index
        FileName    = $fileName
        Size        = $LocalTitle.Size
        Duration    = $LocalTitle.Duration
        SourceFile  = $LocalTitle.SourceFile
        DiscDBTitle = $DbTitle
    }
}

function Get-ResolutionRank {
    # Map a DiscDB disc's format (falling back to its main-feature video track resolution)
    # to a numeric rank + friendly label, used both to spot cross-disc resolution duplicates
    # and as the {edition-<label>} tag when keeping both copies.
    param([object]$Disc)

    $hint = "$($Disc.format)"
    if ($hint -notmatch '\d') {
        # The format string carried no resolution; peek at the main feature's video track.
        $mainTitle = $Disc.titles | Where-Object { $_.hasItem -and $_.itemType -eq 'MainMovie' } | Select-Object -First 1
        if ($mainTitle -and $mainTitle.tracks) {
            $videoTrack = $mainTitle.tracks | Where-Object { $_.type -eq 'Video' -and $_.resolution } | Select-Object -First 1
            if ($videoTrack) { $hint = "$hint $($videoTrack.resolution)" }
        }
    }

    $h = $hint.ToLower()
    if ($h -match '2160|4k|uhd|ultra') { return @{ Rank = 3; Label = '4K' } }
    if ($h -match '1080|blu-?ray|bd')  { return @{ Rank = 2; Label = '1080p' } }
    if ($h -match '720')               { return @{ Rank = 1; Label = '720p' } }
    if ($h -match '480|dvd')           { return @{ Rank = 0; Label = 'DVD' } }
    $label = if ($Disc.format) { $Disc.format } else { 'Disc' }
    return @{ Rank = 1; Label = $label }
}

function Get-MainFeatureDuplication {
    # Detect when the same main feature appears on more than one disc at *different*
    # resolutions (e.g. a 4K UHD + 1080p Blu-ray combo). Returns $null when there's no such
    # cross-disc duplicate: single disc, no DiscDB disc list, or every copy is the same
    # resolution (those are treated as editions and left untouched).
    param([object]$ReleaseData)

    if (-not $ReleaseData -or -not $ReleaseData.Release -or -not $ReleaseData.Release.discs) { return $null }

    $mainDiscs = @()
    foreach ($disc in $ReleaseData.Release.discs) {
        $mainTitle = $disc.titles | Where-Object { $_.hasItem -and $_.itemType -eq 'MainMovie' } | Select-Object -First 1
        if (-not $mainTitle) { continue }
        $res = Get-ResolutionRank -Disc $disc
        $mainTitleName = if ($mainTitle.item) { $mainTitle.item.title } else { $mainTitle.description }
        $mainDiscs += @{
            DiscIndex = $disc.index
            Label     = $res.Label
            Rank      = $res.Rank
            MainTitle = $mainTitleName
            HasExtras = (@($disc.titles | Where-Object { $_.hasItem -and $_.itemType -ne 'MainMovie' }).Count -gt 0)
        }
    }

    if (@($mainDiscs).Count -lt 2) { return $null }

    $distinctRanks = @($mainDiscs | ForEach-Object { $_.Rank } | Select-Object -Unique)
    if ($distinctRanks.Count -lt 2) { return $null }

    return @{
        Discs   = $mainDiscs
        MaxRank = ($mainDiscs | Measure-Object -Property Rank -Maximum).Maximum
    }
}

function Resolve-MainFeaturePolicy {
    # Given a detected cross-disc main-feature duplicate, return 'HighestOnly' or 'Both'.
    # Honors the -MainFeature switch; otherwise prompts the user once (recommended: HighestOnly).
    param([object]$Duplication)

    if ($MainFeature -eq 'HighestOnly' -or $MainFeature -eq 'Both') {
        Write-Log "Main-feature policy preset via -MainFeature: $MainFeature" -Level Info
        return $MainFeature
    }

    Write-Host ""
    Write-Host "============================================================" -ForegroundColor Yellow
    Write-Host "  Multiple resolutions of the main feature detected" -ForegroundColor Yellow
    Write-Host "============================================================" -ForegroundColor Yellow
    Write-Host ""
    Write-Host "This release has the main feature on more than one disc at different resolutions:" -ForegroundColor White
    foreach ($d in ($Duplication.Discs | Sort-Object { - $_.Rank })) {
        $extra = if ($d.HasExtras) { "  (+ extras)" } else { "" }
        Write-Host ("    - {0,-6} disc -> {1}{2}" -f $d.Label, $d.MainTitle, $extra) -ForegroundColor White
    }
    Write-Host ""
    Write-Host "How do you want to handle the duplicate main movie?" -ForegroundColor Yellow
    Write-Host "  [H] Highest resolution only - main movie from the highest-res disc, extras from the rest (recommended)" -ForegroundColor White
    Write-Host "  [B] Both - rip the main movie from every disc (tagged by resolution)" -ForegroundColor White
    Write-Host ""

    $response = Read-Host "Choose an option (H/B)"
    if ($response -match '^[Bb]') {
        Write-Log "Main-feature policy: Both (keep all resolutions)" -Level Info
        return 'Both'
    }
    Write-Log "Main-feature policy: HighestOnly (drop lower-res duplicate main features)" -Level Info
    return 'HighestOnly'
}

function Get-DiscTitleMapping {
    param(
        [object]$DiscInfo,
        [object]$ReleaseData,
        [int]$DiscIndex
    )

    if (-not $ReleaseData -or -not $ReleaseData.Release.discs) {
        return @{
            Source = "Generic"
            Titles = $DiscInfo.Titles | ForEach-Object {
                @{
                    Index      = $_.Index
                    FileName   = "Title_$($_.Index.ToString('00'))"
                    Size       = $_.Size
                    Duration   = $_.Duration
                    SourceFile = $_.SourceFile
                }
            }
        }
    }

    # Find matching disc in DiscDB
    $discDBDisc = $null
    if ($DiscInfo.ContentHash) {
        $discDBDisc = $ReleaseData.Release.discs | Where-Object { $_.contentHash -eq $DiscInfo.ContentHash } | Select-Object -First 1
    }
    if (-not $discDBDisc) {
        $discDBDisc = $ReleaseData.Release.discs | Where-Object { $_.index -eq $DiscIndex } | Select-Object -First 1
    }

    if (-not $discDBDisc -or -not $discDBDisc.titles) {
        return @{
            Source           = "Generic"
            Titles           = $DiscInfo.Titles | ForEach-Object {
                @{
                    Index      = $_.Index
                    FileName   = "Title_$($_.Index.ToString('00'))"
                    Size       = $_.Size
                    Duration   = $_.Duration
                    SourceFile = $_.SourceFile
                }
            }
            MatchedDiscIndex = $DiscIndex # No change
        }
    }

    Write-Log "Matched disc in DiscDB! Disc index: $($discDBDisc.index)" -Level Info



    # Identify main features from DiscDB first for edition logic
    $dbMainFeatures = $discDBDisc.titles | Where-Object { $_.hasItem -and $_.itemType -eq "MainMovie" }
    $hasMultipleEditions = $dbMainFeatures.Count -gt 1
    
    # Build mapping
    $mappedTitles = @()

    # Iterate over DiscDB titles that have content
    $targetDbTitles = $discDBDisc.titles | Where-Object { $_.hasItem } | Sort-Object index

    # Resolution-dedup policy (set once when a cross-disc duplicate main feature was detected).
    # HighestOnly drops this disc's main feature when a higher-res copy lives elsewhere; Both
    # keeps every copy but tags the main feature with its resolution so the files don't collide.
    $resolutionEdition = ""
    $policy = $ReleaseData.MainFeaturePolicy
    if ($policy) {
        $discRes = Get-ResolutionRank -Disc $discDBDisc
        if ($policy -eq 'HighestOnly' -and $discRes.Rank -lt $ReleaseData.MainFeatureMaxRank) {
            $before = @($targetDbTitles).Count
            $targetDbTitles = $targetDbTitles | Where-Object { $_.itemType -ne 'MainMovie' }
            $dropped = $before - @($targetDbTitles).Count
            if ($dropped -gt 0) {
                Write-Log "Skipping $dropped duplicate main feature title(s) on this $($discRes.Label) disc (higher-res copy exists on another disc)." -Level Info
            }
        }
        elseif ($policy -eq 'Both') {
            $resolutionEdition = $discRes.Label
        }
    }

    # Track which local title indices have been claimed so we don't assign one twice.
    $claimedLocalIndices = New-Object System.Collections.Generic.HashSet[int]

    # Pass 1: strict matching (2s duration tolerance).
    $unmatchedDbTitles = @()
    foreach ($dbTitle in $targetDbTitles) {
        $match = Find-LocalTitleMatch -DbTitle $dbTitle -LocalTitles $DiscInfo.Titles -Claimed $claimedLocalIndices -DurationToleranceSec 2
        if ($match) {
            $claimedLocalIndices.Add([int]$match.Title.Index) | Out-Null
            Write-Log "  Matched DiscDB Title $($dbTitle.index) -> Local Title $($match.Title.Index) via $($match.Tier)" -Level Info
            $localTitle = $match.Title
        }
        else {
            $unmatchedDbTitles += $dbTitle
            continue
        }

        $entry = New-MappedTitle -ReleaseData $ReleaseData -DbTitle $dbTitle -LocalTitle $localTitle -HasMultipleEditions $hasMultipleEditions -ResolutionEdition $resolutionEdition
        Write-Log "  Mapped: DiscDB '$($dbTitle.item.title)' ($($dbTitle.sourceFile)) -> Local Title $($localTitle.Index) -> $($entry.FileName)" -Level Debug
        $mappedTitles += $entry
    }

    # Pass 2: try to resolve orphaned DiscDB titles against unclaimed local titles
    # using a wider duration tolerance. Catches re-presses where playlist names,
    # segment maps, and indices have all shifted but runtimes survived.
    if ($unmatchedDbTitles.Count -gt 0) {
        Write-Log "Re-attempting $($unmatchedDbTitles.Count) unmatched DiscDB titles with relaxed tolerance." -Level Info
        foreach ($dbTitle in $unmatchedDbTitles) {
            $match = Find-LocalTitleMatch -DbTitle $dbTitle -LocalTitles $DiscInfo.Titles -Claimed $claimedLocalIndices -DurationToleranceSec 5
            if (-not $match) {
                Write-Log "  No local match for DiscDB Title $($dbTitle.index) ($($dbTitle.item.title))." -Level Warning
                continue
            }
            $claimedLocalIndices.Add([int]$match.Title.Index) | Out-Null
            Write-Log "  Matched (relaxed) DiscDB Title $($dbTitle.index) -> Local Title $($match.Title.Index) via $($match.Tier)" -Level Info
            $localTitle = $match.Title

            $mappedTitles += New-MappedTitle -ReleaseData $ReleaseData -DbTitle $dbTitle -LocalTitle $localTitle -HasMultipleEditions $hasMultipleEditions -ResolutionEdition $resolutionEdition
        }
    }
    
    return @{
        Source           = "DiscDB"
        Titles           = $mappedTitles
        MatchedDiscIndex = $discDBDisc.index
    }
}


# ============================================================================
# Main Script
# ============================================================================

function Resolve-OutputPath {
    # Root a relative path (like .\Output) against the CWD FIRST so a not-yet-existing target
    # still becomes the requested absolute path, then normalize via Resolve-Path only if it
    # already exists. Never falls back to the CWD on a miss.
    param([string]$Path)

    if (-not [System.IO.Path]::IsPathRooted($Path)) {
        $Path = Join-Path (Get-Location).Path $Path
    }
    $resolved = Resolve-Path -Path $Path -ErrorAction SilentlyContinue
    if ($resolved) { return $resolved.Path }
    return $Path
}

function Get-DiscMediaInfo {
    # Compute the content hash and read+parse the disc via MakeMKV. Returns the parsed DiscInfo
    # (ContentHash populated) plus the raw MakeMKV output (kept for the disc summary).
    param([int]$DriveIndex)

    $contentHash = Get-DiscContentHash -DriveIndex $DriveIndex
    if ($contentHash) { Write-Log "Content Hash: $contentHash" -Level Info }
    else { Write-Log "Could not calculate content hash" -Level Warning }

    $makemkvOutput = Get-MakeMKVDiscInfo -DriveIndex $DriveIndex
    $discInfo = Parse-MakeMKVOutput -Output $makemkvOutput
    $discInfo.ContentHash = $contentHash

    Write-Log "Disc Name: $($discInfo.Name)" -Level Info
    Write-Log "Found $($discInfo.Titles.Count) titles on disc (where minimum length > $MinLength seconds)" -Level Info

    if ($discInfo.Titles.Count -eq 0 -and $discInfo.Errors.Count -gt 0) {
        Write-Log "MakeMKV returned 0 titles but reported errors. This is likely due to hardware issues, AACS revocation, or dirty disc." -Level Warning
        Write-Log "Top Errors:" -Level Warning
        $discInfo.Errors | Select-Object -First 5 | ForEach-Object { Write-Log "  $_" -Level Warning }
    }

    return @{ DiscInfo = $discInfo; RawOutput = $makemkvOutput }
}

function Save-CoverArt {
    # Download the cover into the disc folder (beside the MKVs). Returns the saved path or $null.
    param([string]$ImageUrl, [string]$OutputDir)

    if (-not $ImageUrl) { return $null }
    $imagePath = Join-Path $OutputDir "front.jpg"
    if (Test-Path $imagePath) { return $imagePath }

    try {
        Invoke-WebRequest -Uri $ImageUrl -OutFile $imagePath -UserAgent $WebUserAgent -TimeoutSec $WebTimeoutSec
        return $imagePath
    }
    catch {
        Write-Log "Failed to download cover image: $_" -Level Warning
        return $null
    }
}

function Invoke-TitleRips {
    # Disk-space guard, then rip each mapped title and export the title->file mapping CSV.
    param([object]$Mapping, [int]$DriveIndex, [string]$OutputDir)

    $totalSize = ($Mapping.Titles | Measure-Object -Property Size -Sum).Sum
    if (-not (Test-DiskSpace -Path $OutputDir -RequiredBytes $totalSize)) {
        throw "Insufficient disk space on target drive. Required: $([math]::Round($totalSize / 1GB, 2)) GB (+5% buffer)."
    }

    foreach ($t in $Mapping.Titles) {
        Invoke-MakeMKVRip -DriveIndex $DriveIndex -TitleIndex $t.Index -OutputPath $OutputDir -OutputFileName $t.FileName -SourceFile $t.SourceFile
    }

    Export-TitleMapping -Path $OutputDir -Mapping $Mapping
}

function Invoke-DiscRip {
    # Orchestrate one disc: read it, identify the release, map titles, write metadata, and rip.
    param(
        [string]$UPC,
        [int]$DriveIndex,
        [string]$OutputPath,
        [int]$DiscNumber = 1,
        [object]$ReleaseData = $null,
        [string]$ASIN = $null
    )

    $OutputPath = Resolve-OutputPath -Path $OutputPath

    # Disc media (content hash + MakeMKV scan)
    $media = Get-DiscMediaInfo -DriveIndex $DriveIndex
    $discInfo = $media.DiscInfo

    # Release info (looked up once on disc 1, reused for the rest)
    if (-not $ReleaseData) {
        $ReleaseData = Get-ReleaseInfo -UPC $UPC -ASIN $ASIN -DiscInfo $discInfo -DriveIndex $DriveIndex
        if ($ReleaseData) { $ASIN = $ReleaseData.Release.asin }
    }
    else {
        Write-Log "Using cached release information" -Level Info
        if (-not $ASIN) { $ASIN = $ReleaseData.Release.asin }
    }
    if (-not $ReleaseData) {
        throw "Could not determine media information (DiscDB, Amazon, and Label fallback failed)."
    }

    # Decide once (on the first disc) how to handle a main feature that ships on multiple discs
    # at different resolutions. The choice rides on the cached ReleaseData so later discs inherit
    # it without re-prompting.
    if (-not $ReleaseData.ContainsKey('MainFeaturePolicy')) {
        $dup = Get-MainFeatureDuplication -ReleaseData $ReleaseData
        if ($dup) {
            $ReleaseData.MainFeaturePolicy = Resolve-MainFeaturePolicy -Duplication $dup
            $ReleaseData.MainFeatureMaxRank = $dup.MaxRank
        }
    }

    # Map titles; the matched DiscDB disc may override the disc index
    $currentDiscIndex = $DiscNumber - 1
    $mapping = Get-DiscTitleMapping -DiscInfo $discInfo -ReleaseData $ReleaseData -DiscIndex $currentDiscIndex
    if ($mapping.Source -eq "DiscDB" -and $null -ne $mapping.MatchedDiscIndex) {
        $currentDiscIndex = $mapping.MatchedDiscIndex
    }

    # Output directory: BasePath/<Media (Year)>/<Release Title>/Disc_<n>
    $mediaName = "$($ReleaseData.MediaItem.title) ($($ReleaseData.MediaItem.year))" -replace '[\\/:*?"<>|]', '_'
    $releaseTitle = $ReleaseData.Release.fullTitle -replace '[\\/:*?"<>|]', '_'
    $outputDir = New-OutputDirectory -BasePath $OutputPath -MediaName $mediaName -ReleaseName $releaseTitle -DiscIndex $currentDiscIndex
    Write-Log "Output directory: $outputDir" -Level Info

    # Cover art + disc summary
    $finalImagePath = Save-CoverArt -ImageUrl $ReleaseData.ImageUrl -OutputDir $outputDir
    Save-DiscSummary -Path $outputDir -MakeMKVOutput $media.RawOutput -ParsedInfo $discInfo

    # Rip (or skip in metadata-only mode)
    $titlesToRip = $mapping.Titles
    if (-not $titlesToRip -or $titlesToRip.Count -eq 0) {
        Write-Log "No titles mapped to rip." -Level Warning
    }
    else {
        if ($mapping.Source -eq "DiscDB") { Write-Log "Using DiscDB metadata mapping" -Level Info }
        else { Write-Log "Using Generic naming (No DiscDB match)" -Level Warning }
        Write-Log "Will rip $($titlesToRip.Count) titles (where minimum length > $MinLength seconds)" -Level Info

        if ($MetadataOnly) {
            Write-Log "METADATA ONLY MODE: Skipping ripping" -Level Warning
        }
        else {
            Invoke-TitleRips -Mapping $mapping -DriveIndex $DriveIndex -OutputDir $outputDir
        }
    }

    if ($MetadataOnly) { Write-Log "Metadata generation completed!" -Level Info }
    else { Write-Log "Disc ripping completed!" -Level Info }

    return @{
        Success         = $true
        DiscIndex       = $currentDiscIndex
        ContentHash     = $discInfo.ContentHash
        TitlesProcessed = $titlesToRip.Count
        ReleaseData     = $ReleaseData
        ASIN            = $ASIN
        ImagePath       = $finalImagePath
        OutputDir       = $outputDir
        Mapping         = $mapping
    }
}

function Get-NonCollidingPath {
    # Return $Path if free, otherwise the same path with " (2)", " (3)", ... before the extension.
    param([string]$Path)

    if (-not (Test-Path -LiteralPath $Path)) { return $Path }
    $dir = Split-Path -Path $Path -Parent
    $name = [System.IO.Path]::GetFileNameWithoutExtension($Path)
    $ext = [System.IO.Path]::GetExtension($Path)
    $i = 2
    do {
        $candidate = Join-Path $dir ("{0} ({1}){2}" -f $name, $i, $ext)
        $i++
    } while (Test-Path -LiteralPath $candidate)
    return $candidate
}

function Invoke-PlexConsolidation {
    # Flatten the per-disc output (BasePath/<Media>/<Release>/Disc_N/*.mkv) into a single
    # Plex folder at BasePath/<Media>/: movies go flat (extras keep their Plex -suffix names),
    # TV episodes are routed into "Season NN" subfolders. The disc cover becomes poster.jpg and
    # the diagnostic sidecars are preserved under a disc-info/ subfolder before the now-empty
    # release folders are removed.
    param([object[]]$ProcessedDiscs)

    $withDirs = @($ProcessedDiscs | Where-Object { $_.OutputDir -and (Test-Path -LiteralPath $_.OutputDir) })
    if ($withDirs.Count -eq 0) {
        Write-Log "Consolidation: no disc output folders found; nothing to do." -Level Warning
        return
    }

    # The Plex media folder is the grandparent of a Disc_N folder: BasePath/<Media>.
    $targetRoot = Split-Path -Parent (Split-Path -Parent $withDirs[0].OutputDir)
    $mediaItem = $withDirs[0].ReleaseData.MediaItem
    $isTV = $mediaItem.type -eq 'TV' -or $mediaItem.type -eq 'Series'

    Write-Log "Consolidating $($withDirs.Count) disc(s) into Plex folder: $targetRoot" -Level Info

    $movedCount = 0
    $releaseFolders = New-Object System.Collections.Generic.HashSet[string]
    $posterSet = $false

    foreach ($disc in $withDirs) {
        $releaseFolders.Add((Split-Path -Parent $disc.OutputDir)) | Out-Null

        $titles = if ($disc.Mapping -and $disc.Mapping.Titles) { @($disc.Mapping.Titles) } else { @() }
        foreach ($t in $titles) {
            $srcPath = Join-Path $disc.OutputDir "$($t.FileName).mkv"
            if (-not (Test-Path -LiteralPath $srcPath)) { continue }

            # TV episodes land in a per-season subfolder; everything else stays at the root.
            $destFolder = $targetRoot
            if ($isTV -and $t.DiscDBTitle -and $t.DiscDBTitle.item -and $t.DiscDBTitle.item.season) {
                $seasonNum = 0
                if ([int]::TryParse([string]$t.DiscDBTitle.item.season, [ref]$seasonNum)) {
                    $destFolder = Join-Path $targetRoot ("Season {0:D2}" -f $seasonNum)
                    New-Item -ItemType Directory -Path $destFolder -Force | Out-Null
                }
            }

            $destPath = Get-NonCollidingPath -Path (Join-Path $destFolder "$($t.FileName).mkv")
            Move-Item -LiteralPath $srcPath -Destination $destPath -Force
            $movedCount++
        }

        # First available disc cover becomes the Plex poster.
        if (-not $posterSet) {
            $front = Join-Path $disc.OutputDir "front.jpg"
            $poster = Join-Path $targetRoot "poster.jpg"
            if ((Test-Path -LiteralPath $front) -and -not (Test-Path -LiteralPath $poster)) {
                Copy-Item -LiteralPath $front -Destination $poster -Force
                $posterSet = $true
            }
        }

        # Preserve the per-disc diagnostic sidecars (summaries, mapping CSV, cover) rather than
        # deleting them outright; Plex ignores the folder since it holds no video.
        $sidecars = @(Get-ChildItem -LiteralPath $disc.OutputDir -File | Where-Object { $_.Extension -ne '.mkv' })
        if ($sidecars.Count -gt 0) {
            $infoDir = Join-Path (Join-Path $targetRoot 'disc-info') (Split-Path -Leaf $disc.OutputDir)
            New-Item -ItemType Directory -Path $infoDir -Force | Out-Null
            foreach ($s in $sidecars) {
                Move-Item -LiteralPath $s.FullName -Destination (Get-NonCollidingPath -Path (Join-Path $infoDir $s.Name)) -Force
            }
        }
    }

    # Remove the intermediate release/Disc folders, but only once they hold no .mkv we failed to move.
    foreach ($rf in $releaseFolders) {
        if (-not (Test-Path -LiteralPath $rf)) { continue }
        $leftover = @(Get-ChildItem -LiteralPath $rf -Recurse -File -Filter *.mkv -ErrorAction SilentlyContinue)
        if ($leftover.Count -gt 0) {
            Write-Log "Leaving '$rf' in place ($($leftover.Count) unmoved .mkv file(s))." -Level Warning
            continue
        }
        Remove-Item -LiteralPath $rf -Recurse -Force
    }

    Write-Host ""
    Write-Host "Consolidated $movedCount file(s) into Plex folder:" -ForegroundColor Green
    Write-Host "  $targetRoot" -ForegroundColor White
    Write-Log "Consolidation moved $movedCount file(s) to $targetRoot" -Level Info
}

# ============================================================================
# Main Execution Loop
# ============================================================================

try {
    Write-Log "Starting disc ripper for UPC: $UPC" -Level Info
    if ($MetadataOnly) {
        Write-Log "METADATA ONLY MODE: Only generating disc metadata files, no ripping" -Level Warning
    }
    Write-Log "Output path: $OutputPath" -Level Info
    Write-Host ""

    # First, lookup release information once (shared across all discs)
    $releaseData = $null
    $asin = $null

    $processedDiscs = @()
    $discNumber = 1
    $continueProcessing = $true

    while ($continueProcessing) {
        Write-Host ""
        Write-Host "============================================================" -ForegroundColor Cyan
        Write-Host "  Processing Disc #$discNumber" -ForegroundColor Cyan
        Write-Host "============================================================" -ForegroundColor Cyan
        Write-Host ""

        try {
            # Process the current disc
            $result = Invoke-DiscRip -UPC $UPC -DriveIndex $DriveIndex -OutputPath $OutputPath -DiscNumber $discNumber -ReleaseData $releaseData -ASIN $asin

            if ($result.Success) {
                $processedDiscs += @{
                    Number          = $discNumber
                    DiscIndex       = $result.DiscIndex
                    ContentHash     = $result.ContentHash
                    TitlesProcessed = $result.TitlesProcessed
                    ReleaseData     = $result.ReleaseData
                    ImagePath       = $result.ImagePath
                    OutputDir       = $result.OutputDir
                    Mapping         = $result.Mapping
                }

                # Cache release data for subsequent discs
                if (-not $releaseData -and $result.ReleaseData) {
                    $releaseData = $result.ReleaseData
                    $asin = $result.ASIN
                    Write-Log "Cached release information for subsequent discs" -Level Info
                }
            }

            # Ask if there are more discs
            Write-Host ""
            Write-Host "============================================================" -ForegroundColor Green
            Write-Host "  Disc #$discNumber completed!" -ForegroundColor Green
            Write-Host "============================================================" -ForegroundColor Green
            Write-Host ""
            Write-Host "Do you have another disc from this release to rip?" -ForegroundColor Yellow
            Write-Host "  [Y] Yes - Insert the next disc and press Y" -ForegroundColor White
            Write-Host "  [N] No  - Complete and exit" -ForegroundColor White
            Write-Host ""

            $response = Read-Host "Continue with another disc? (Y/N)"

            # Eject only after the user has acknowledged the disc is done, so the tray
            # doesn't pop while the "another disc?" prompt is still on screen.
            if ($Eject) {
                Eject-Disc -DriveIndex $DriveIndex
            }

            if ($response -match '^[Yy]') {
                Write-Host ""
                Write-Host "Please insert the next disc and press Enter when ready..." -ForegroundColor Yellow
                Read-Host "Press Enter to continue"
                $discNumber++
                $continueProcessing = $true
            }
            else {
                $continueProcessing = $false
            }
        }
        catch {
            Write-Log "Error processing disc #$discNumber : $_" -Level Error
            $hint = Get-ErrorHint -ErrorRecord $_
            if ($hint) { Write-Log "Hint: $hint" -Level Warning }
            Write-Host ""
            Write-Host "An error occurred. Would you like to retry this disc or skip it?" -ForegroundColor Red
            Write-Host "  [R] Retry this disc" -ForegroundColor White
            Write-Host "  [S] Skip and continue to next disc" -ForegroundColor White
            Write-Host "  [Q] Quit" -ForegroundColor White
            Write-Host ""

            $errorResponse = Read-Host "Choose an option (R/S/Q)"

            if ($errorResponse -match '^[Rr]') {
                Write-Host "Retrying disc #$discNumber..." -ForegroundColor Yellow
                continue
            }
            elseif ($errorResponse -match '^[Ss]') {
                Write-Log "Skipping disc #$discNumber" -Level Warning
                $discNumber++

                Write-Host ""
                Write-Host "Insert the next disc and press Enter when ready..." -ForegroundColor Yellow
                Read-Host "Press Enter to continue"
                continue
            }
            else {
                $continueProcessing = $false
            }
        }
    }

    # Summary
    Write-Host ""
    Write-Host "============================================================" -ForegroundColor Green
    Write-Host "  ALL DISCS COMPLETED!" -ForegroundColor Green
    Write-Host "============================================================" -ForegroundColor Green
    Write-Host ""
    Write-Host "Summary:" -ForegroundColor Cyan
    Write-Host "  Total discs processed: $($processedDiscs.Count)" -ForegroundColor White

    foreach ($disc in $processedDiscs) {
        Write-Host ""
        Write-Host "  Disc #$($disc.Number):" -ForegroundColor Yellow
        Write-Host "    Disc Index: $($disc.DiscIndex)" -ForegroundColor White
        Write-Host "    Content Hash: $($disc.ContentHash)" -ForegroundColor White
        Write-Host "    Titles Processed: $($disc.TitlesProcessed)" -ForegroundColor White

        # If not matched in DiscDB, output additional details
        if ($disc.ReleaseData.Source -ne 'DiscDB') {
            Write-Host ""
            Write-Host "    Release NOT found in DiscDB. Details:" -ForegroundColor Magenta
            Write-Host "      ASIN:         $($disc.ReleaseData.Release.asin)" -ForegroundColor White
            Write-Host "      UPC:          $($disc.ReleaseData.Release.upc)" -ForegroundColor White
            
            if ($disc.ReleaseData.Release.releaseDate) {
                Write-Host "      Release Date: $($disc.ReleaseData.Release.releaseDate.ToString('yyyy-MM-dd'))" -ForegroundColor White
            }
            
            Write-Host "      Title:        $($disc.ReleaseData.Release.fullTitle)" -ForegroundColor White
            
            if ($disc.ImagePath) {
                Write-Host "      Image Path:   $($disc.ImagePath)" -ForegroundColor White
            }
        }
    }

    # Offer to consolidate a multi-disc release into a single Plex folder.
    if (-not $MetadataOnly -and $processedDiscs.Count -gt 1) {
        $doConsolidate = switch ($Consolidate) {
            'Yes' { $true }
            'No' { $false }
            default {
                Write-Host ""
                Write-Host "You ripped $($processedDiscs.Count) discs from this release." -ForegroundColor Yellow
                Write-Host "Consolidate them into one Plex movie/show folder?" -ForegroundColor Yellow
                Write-Host "  [Y] Yes - move files into a single <Title (Year)> folder (Plex layout)" -ForegroundColor White
                Write-Host "  [N] No  - leave the per-disc folders as they are" -ForegroundColor White
                Write-Host ""
                (Read-Host "Consolidate into Plex structure? (Y/N)") -match '^[Yy]'
            }
        }

        if ($doConsolidate) {
            Invoke-PlexConsolidation -ProcessedDiscs $processedDiscs
        }
    }

    Write-Host ""
    Write-Log "All operations completed successfully!" -Level Info
}
catch {
    Write-Log "Fatal error: $_" -Level Error
    Write-Log $_.ScriptStackTrace -Level Error
    exit 1
}

# Offline unit test for Get-DiscTitleMapping / Get-OutputFileName / New-MappedTitle:
# covers a movie disc (with an extra), a multi-episode TV disc, illegal filename chars,
# and shuffled local indices (matching must rely on SourceFile, not position).
. "$PSScriptRoot\_LoadRipperFunctions.ps1"

$script:failures = 0
function Assert-Equal($actual, $expected, $label) {
    if ($actual -eq $expected) { Write-Host "  PASS  $label" -ForegroundColor Green }
    else { Write-Host "  FAIL  $label  (expected '$expected', got '$actual')" -ForegroundColor Red; $script:failures++ }
}

Write-Host "Test-TitleMapping" -ForegroundColor Cyan

# --- Movie disc: main feature + a trailer, local titles in reverse index order ---
$movieRelease = @{
    MediaItem = @{ title = "Rocketman"; year = 2019; type = "Movie" }
    Release   = @{ fullTitle = "Rocketman (2019) 4K"; asin = "X"; discs = @(
        @{ index = 0; contentHash = "H1"; titles = @(
            @{ index = 0; hasItem = $true; itemType = "MainMovie"; sourceFile = "00800.mpls"; segmentMap = "1"; duration = "1:55:00"; id = 1; item = @{ title = "Rocketman"; type = "MainMovie" } },
            @{ index = 1; hasItem = $true; itemType = "Trailer"; sourceFile = "00801.mpls"; segmentMap = "9"; duration = "0:02:00"; id = 2; item = @{ title = "Teaser"; type = "Trailer" } }
        ) }
    ) }
}
$movieDisc = @{ ContentHash = "nohash"; Titles = @(
    @{ Index = 0; SourceFile = "00801.mpls"; SegmentMap = "9"; Duration = "0:02:00"; Size = 1 },
    @{ Index = 1; SourceFile = "00800.mpls"; SegmentMap = "1"; Duration = "1:55:00"; Size = 2 }
) }
$m = Get-DiscTitleMapping -DiscInfo $movieDisc -ReleaseData $movieRelease -DiscIndex 0
Assert-Equal $m.Source "DiscDB" "movie: matched DiscDB"
Assert-Equal $m.Titles.Count 2 "movie: two titles mapped"
$main = $m.Titles | Where-Object { $_.SourceFile -eq "00800.mpls" } | Select-Object -First 1
$trailer = $m.Titles | Where-Object { $_.SourceFile -eq "00801.mpls" } | Select-Object -First 1
Assert-Equal $main.FileName "Rocketman (2019)" "movie: main feature named"
Assert-Equal $main.Index 1 "movie: main feature matched local idx 1 by SourceFile"
Assert-Equal $trailer.FileName "Teaser-trailer" "movie: trailer named as Plex extra"

# --- TV disc: two episodes ---
$tvRelease = @{
    MediaItem = @{ title = "Some Show"; year = 2020; type = "Series" }
    Release   = @{ fullTitle = "Some Show S1"; asin = "Y"; discs = @(
        @{ index = 0; contentHash = "H2"; titles = @(
            @{ index = 0; hasItem = $true; itemType = "episode"; sourceFile = "1.mpls"; duration = "0:42:00"; id = 10; item = @{ title = "Pilot"; type = "episode"; season = "1"; episode = "1" } },
            @{ index = 1; hasItem = $true; itemType = "episode"; sourceFile = "2.mpls"; duration = "0:43:00"; id = 11; item = @{ title = "Second"; type = "episode"; season = "1"; episode = "2" } }
        ) }
    ) }
}
$tvDisc = @{ ContentHash = "nohash"; Titles = @(
    @{ Index = 0; SourceFile = "1.mpls"; Duration = "0:42:00"; Size = 1 },
    @{ Index = 1; SourceFile = "2.mpls"; Duration = "0:43:00"; Size = 2 }
) }
$t = Get-DiscTitleMapping -DiscInfo $tvDisc -ReleaseData $tvRelease -DiscIndex 0
Assert-Equal $t.Titles.Count 2 "tv: two episodes mapped"
$ep1 = $t.Titles | Where-Object { $_.SourceFile -eq "1.mpls" } | Select-Object -First 1
Assert-Equal $ep1.FileName "Some Show S01E01 Pilot" "tv: episode 1 named S01E01"

# --- Illegal filename characters in the title are sanitized ---
$badRelease = @{
    MediaItem = @{ title = 'Sci-Fi: A/B*Test?'; year = 2021; type = "Movie" }
    Release   = @{ fullTitle = "x"; asin = "Z"; discs = @(
        @{ index = 0; contentHash = "H3"; titles = @(
            @{ index = 0; hasItem = $true; itemType = "MainMovie"; sourceFile = "0.mpls"; duration = "1:30:00"; id = 20; item = @{ title = 'Sci-Fi: A/B*Test?'; type = "MainMovie" } }
        ) }
    ) }
}
$badDisc = @{ ContentHash = "nohash"; Titles = @(@{ Index = 0; SourceFile = "0.mpls"; Duration = "1:30:00"; Size = 1 }) }
$b = Get-DiscTitleMapping -DiscInfo $badDisc -ReleaseData $badRelease -DiscIndex 0
$hasIllegal = $b.Titles[0].FileName -match '[\\/:*?"<>|]'
Assert-Equal $hasIllegal $false "illegal chars sanitized out of filename"

# --- Multi-resolution combo pack: 4K disc + Blu-ray disc, both with the main feature ---
# Builds a fresh combo release each time so per-test MainFeaturePolicy keys don't leak.
function New-ComboRelease {
    @{
        MediaItem = @{ title = "Combo Movie"; year = 2019; type = "Movie" }
        Release   = @{ fullTitle = "Combo Movie (2019)"; asin = "C"; discs = @(
            @{ index = 0; contentHash = "C4K"; format = "4K UHD"; titles = @(
                @{ index = 0; hasItem = $true; itemType = "MainMovie"; sourceFile = "00800.mpls"; duration = "2:00:00"; id = 100; item = @{ title = "Combo Movie"; type = "MainMovie" } }
            ) },
            @{ index = 1; contentHash = "CBD"; format = "Blu-ray"; titles = @(
                @{ index = 0; hasItem = $true; itemType = "MainMovie"; sourceFile = "00800.mpls"; duration = "2:00:00"; id = 101; item = @{ title = "Combo Movie"; type = "MainMovie" } },
                @{ index = 1; hasItem = $true; itemType = "Trailer"; sourceFile = "00801.mpls"; duration = "0:02:00"; id = 102; item = @{ title = "Teaser"; type = "Trailer" } }
            ) }
        ) }
    }
}
$disc4K = @{ ContentHash = "nohash"; Titles = @(@{ Index = 0; SourceFile = "00800.mpls"; Duration = "2:00:00"; Size = 9 }) }
$discBD = @{ ContentHash = "nohash"; Titles = @(
    @{ Index = 0; SourceFile = "00800.mpls"; Duration = "2:00:00"; Size = 9 },
    @{ Index = 1; SourceFile = "00801.mpls"; Duration = "0:02:00"; Size = 1 }
) }

# Detection: differing resolutions -> hit, max rank is the 4K disc.
$dup = Get-MainFeatureDuplication -ReleaseData (New-ComboRelease)
Assert-Equal ($null -ne $dup) $true "detect: combo pack flagged as duplicate"
Assert-Equal $dup.MaxRank 3 "detect: max rank is 4K (3)"

# Detection: same resolution on both discs -> no dup (treated as editions).
$sameRes = New-ComboRelease
$sameRes.Release.discs[0].format = "Blu-ray"
Assert-Equal ($null -eq (Get-MainFeatureDuplication -ReleaseData $sameRes)) $true "detect: same-resolution discs are not flagged"

# Detection: single disc -> no dup.
$single = New-ComboRelease
$single.Release.discs = @($single.Release.discs[0])
Assert-Equal ($null -eq (Get-MainFeatureDuplication -ReleaseData $single)) $true "detect: single disc not flagged"

# HighestOnly: Blu-ray disc drops the duplicate main feature, keeps the trailer.
$relHO = New-ComboRelease; $relHO.MainFeaturePolicy = 'HighestOnly'; $relHO.MainFeatureMaxRank = 3
$hoBD = Get-DiscTitleMapping -DiscInfo $discBD -ReleaseData $relHO -DiscIndex 1
Assert-Equal $hoBD.Titles.Count 1 "HighestOnly: Blu-ray keeps only the trailer"
Assert-Equal $hoBD.Titles[0].FileName "Teaser-trailer" "HighestOnly: Blu-ray title is the trailer"
# HighestOnly: 4K disc keeps the main feature.
$relHO2 = New-ComboRelease; $relHO2.MainFeaturePolicy = 'HighestOnly'; $relHO2.MainFeatureMaxRank = 3
$ho4K = Get-DiscTitleMapping -DiscInfo $disc4K -ReleaseData $relHO2 -DiscIndex 0
Assert-Equal $ho4K.Titles.Count 1 "HighestOnly: 4K keeps the main feature"
Assert-Equal $ho4K.Titles[0].FileName "Combo Movie (2019)" "HighestOnly: 4K main feature untagged"

# Both: each disc keeps the main feature, tagged by resolution.
$relB = New-ComboRelease; $relB.MainFeaturePolicy = 'Both'; $relB.MainFeatureMaxRank = 3
$b4K = Get-DiscTitleMapping -DiscInfo $disc4K -ReleaseData $relB -DiscIndex 0
Assert-Equal $b4K.Titles[0].FileName "Combo Movie (2019) {edition-4K}" "Both: 4K main tagged 4K"
$relB2 = New-ComboRelease; $relB2.MainFeaturePolicy = 'Both'; $relB2.MainFeatureMaxRank = 3
$bBD = Get-DiscTitleMapping -DiscInfo $discBD -ReleaseData $relB2 -DiscIndex 1
$bMain = $bBD.Titles | Where-Object { $_.SourceFile -eq "00800.mpls" } | Select-Object -First 1
$bTrailer = $bBD.Titles | Where-Object { $_.SourceFile -eq "00801.mpls" } | Select-Object -First 1
Assert-Equal $bMain.FileName "Combo Movie (2019) {edition-1080p}" "Both: Blu-ray main tagged 1080p"
Assert-Equal $bTrailer.FileName "Teaser-trailer" "Both: trailer name unaffected by resolution tag"

if ($script:failures -gt 0) { Write-Host "`n$script:failures assertion(s) failed." -ForegroundColor Red; exit 1 }
Write-Host "`nAll assertions passed." -ForegroundColor Green

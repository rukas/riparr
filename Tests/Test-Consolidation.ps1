# Offline test for Invoke-PlexConsolidation: builds a fake per-disc output tree on disk,
# runs consolidation, and asserts the resulting Plex folder layout (movie flat + extras,
# TV season subfolders, poster, preserved sidecars, removed intermediates).
. "$PSScriptRoot\_LoadRipperFunctions.ps1"

$script:failures = 0
function Assert-True($cond, $label) {
    if ($cond) { Write-Host "  PASS  $label" -ForegroundColor Green }
    else { Write-Host "  FAIL  $label" -ForegroundColor Red; $script:failures++ }
}

function New-Dummy([string]$Path) {
    New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force | Out-Null
    Set-Content -LiteralPath $Path -Value 'x'
}

Write-Host "Test-Consolidation" -ForegroundColor Cyan

# ---------------------------------------------------------------------------
# Movie combo: 4K disc (main feature) + Blu-ray disc (two extras), one release.
# ---------------------------------------------------------------------------
$base = Join-Path ([System.IO.Path]::GetTempPath()) ("ripper-consol-" + [guid]::NewGuid())
$rel = Join-Path $base "Movie (2019)\2025 4K UHD"
$disc0 = Join-Path $rel "Disc_0"
$disc1 = Join-Path $rel "Disc_1"
New-Dummy (Join-Path $disc0 "Movie (2019).mkv")
New-Dummy (Join-Path $disc0 "front.jpg")
New-Dummy (Join-Path $disc0 "disc_summary.txt")
New-Dummy (Join-Path $disc1 "Teaser-trailer.mkv")
New-Dummy (Join-Path $disc1 "Some Featurette-other.mkv")
New-Dummy (Join-Path $disc1 "front.jpg")

$movieRd = @{ MediaItem = @{ title = "Movie"; year = 2019; type = "Movie" } }
$procMovie = @(
    @{ OutputDir = $disc0; ReleaseData = $movieRd; Mapping = @{ Titles = @(
        @{ FileName = "Movie (2019)"; DiscDBTitle = @{ itemType = "MainMovie"; item = @{} } }
    ) } },
    @{ OutputDir = $disc1; ReleaseData = $movieRd; Mapping = @{ Titles = @(
        @{ FileName = "Teaser-trailer"; DiscDBTitle = @{ itemType = "Trailer"; item = @{} } },
        @{ FileName = "Some Featurette-other"; DiscDBTitle = @{ itemType = "Extra"; item = @{} } }
    ) } }
)

Invoke-PlexConsolidation -ProcessedDiscs $procMovie | Out-Null
$movieRoot = Join-Path $base "Movie (2019)"
Assert-True (Test-Path -LiteralPath (Join-Path $movieRoot "Movie (2019).mkv")) "movie: main feature at folder root"
Assert-True (Test-Path -LiteralPath (Join-Path $movieRoot "Teaser-trailer.mkv")) "movie: trailer extra at folder root"
Assert-True (Test-Path -LiteralPath (Join-Path $movieRoot "Some Featurette-other.mkv")) "movie: other extra at folder root"
Assert-True (Test-Path -LiteralPath (Join-Path $movieRoot "poster.jpg")) "movie: cover saved as poster.jpg"
Assert-True (-not (Test-Path -LiteralPath $rel)) "movie: intermediate release folder removed"
Assert-True (Test-Path -LiteralPath (Join-Path $movieRoot "disc-info\Disc_0\disc_summary.txt")) "movie: diagnostic sidecar preserved"

# ---------------------------------------------------------------------------
# TV box set: one disc with two episodes -> routed into a Season subfolder.
# ---------------------------------------------------------------------------
$base2 = Join-Path ([System.IO.Path]::GetTempPath()) ("ripper-consol-tv-" + [guid]::NewGuid())
$tvDisc = Join-Path $base2 "Show (2020)\S1\Disc_0"
New-Dummy (Join-Path $tvDisc "Show S01E01 Pilot.mkv")
New-Dummy (Join-Path $tvDisc "Show S01E02 Two.mkv")

$tvRd = @{ MediaItem = @{ title = "Show"; year = 2020; type = "Series" } }
$procTv = @(
    @{ OutputDir = $tvDisc; ReleaseData = $tvRd; Mapping = @{ Titles = @(
        @{ FileName = "Show S01E01 Pilot"; DiscDBTitle = @{ itemType = "episode"; item = @{ season = "1"; episode = "1" } } },
        @{ FileName = "Show S01E02 Two"; DiscDBTitle = @{ itemType = "episode"; item = @{ season = "1"; episode = "2" } } }
    ) } }
)

Invoke-PlexConsolidation -ProcessedDiscs $procTv | Out-Null
$showRoot = Join-Path $base2 "Show (2020)"
Assert-True (Test-Path -LiteralPath (Join-Path $showRoot "Season 01\Show S01E01 Pilot.mkv")) "tv: episode 1 in Season 01"
Assert-True (Test-Path -LiteralPath (Join-Path $showRoot "Season 01\Show S01E02 Two.mkv")) "tv: episode 2 in Season 01"

# Cleanup (best effort)
Remove-Item -LiteralPath $base -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $base2 -Recurse -Force -ErrorAction SilentlyContinue

if ($script:failures -gt 0) { Write-Host "`n$script:failures assertion(s) failed." -ForegroundColor Red; exit 1 }
Write-Host "`nAll assertions passed." -ForegroundColor Green

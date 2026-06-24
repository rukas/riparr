# Test script to verify content hash lookup in DiscDB

$DiscDBApiUrl = "https://thediscdb.com/graphql/"
$ContentHash = "75B3CA0D188EF777CA1787EC50C323F0"

Write-Host "Testing content hash lookup for: $ContentHash" -ForegroundColor Cyan

$query = @"
query GetReleaseByContentHash {
  mediaItems(first: 1, where: { releases: { some: { discs: { some: { contentHash: { eq: "$ContentHash" } } } } } }) {
    nodes {
      id
      title
      year
      type
      releases(where: { discs: { some: { contentHash: { eq: "$ContentHash" } } } }) {
        id
        title
        asin
        upc
        fullTitle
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
            itemType
            hasItem
            item {
              title
              season
              episode
              type
            }
          }
        }
      }
    }
  }
}
"@

$body = @{
    query = $query
} | ConvertTo-Json -Depth 10

try {
    Write-Host "Querying DiscDB..." -ForegroundColor Yellow
    $response = Invoke-RestMethod -Uri $DiscDBApiUrl -Method Post -Body $body -ContentType "application/json"

    if ($response.data.mediaItems.nodes.Count -gt 0) {
        $mediaItem = $response.data.mediaItems.nodes[0]
        $release = $mediaItem.releases[0]

        Write-Host "`nSUCCESS! Found release:" -ForegroundColor Green
        Write-Host "  Title: $($mediaItem.title) ($($mediaItem.year))" -ForegroundColor White
        Write-Host "  Release: $($release.fullTitle)" -ForegroundColor White
        Write-Host "  ASIN: $($release.asin)" -ForegroundColor White
        Write-Host "  UPC: $($release.upc)" -ForegroundColor White
        Write-Host "  Discs: $($release.discs.Count)" -ForegroundColor White

        foreach ($disc in $release.discs) {
            Write-Host "`n  Disc $($disc.index): $($disc.name)" -ForegroundColor Cyan
            Write-Host "    Content Hash: $($disc.contentHash)" -ForegroundColor Gray
            Write-Host "    Titles with items: $(($disc.titles | Where-Object { $_.hasItem }).Count) / $($disc.titles.Count)" -ForegroundColor Gray

            $titlesWithItems = $disc.titles | Where-Object { $_.hasItem }
            if ($titlesWithItems.Count -gt 0) {
                Write-Host "    Mapped titles:" -ForegroundColor Yellow
                foreach ($title in $titlesWithItems | Select-Object -First 5) {
                    if ($title.item.season) {
                        Write-Host "      Title $($title.index): $($title.item.title) (S$($title.item.season)E$($title.item.episode))" -ForegroundColor White
                    }
                    else {
                        Write-Host "      Title $($title.index): $($title.item.title)" -ForegroundColor White
                    }
                }
                if ($titlesWithItems.Count -gt 5) {
                    Write-Host "      ... and $($titlesWithItems.Count - 5) more" -ForegroundColor Gray
                }
            }
        }
    }
    else {
        Write-Host "`nNo release found for content hash: $ContentHash" -ForegroundColor Red
    }
}
catch {
    Write-Host "`nERROR: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host $_.ScriptStackTrace -ForegroundColor DarkRed
}

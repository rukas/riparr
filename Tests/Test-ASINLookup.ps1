# Test script to see what contentHash DiscDB has for Rocketman

$DiscDBApiUrl = "https://thediscdb.com/graphql/"
$ASIN = "B07RR74NZC"

Write-Host "Testing ASIN lookup for: $ASIN" -ForegroundColor Cyan

$query = @"
query GetReleaseByASIN {
  mediaItems(first: 1, where: { releases: { some: { asin: { eq: "$ASIN" } } } }) {
    nodes {
      id
      title
      year
      releases(where: { asin: { eq: "$ASIN" } }) {
        id
        title
        fullTitle
        discs {
          index
          name
          contentHash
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

        Write-Host "`nRelease: $($release.fullTitle)" -ForegroundColor Green
        Write-Host "Discs:" -ForegroundColor Cyan
        foreach ($disc in $release.discs) {
            Write-Host "  Disc $($disc.index): $($disc.name)" -ForegroundColor White
            Write-Host "    Content Hash: '$($disc.contentHash)'" -ForegroundColor Yellow
        }
    }
    else {
        Write-Host "`nNo release found" -ForegroundColor Red
    }
}
catch {
    Write-Host "`nERROR: $($_.Exception.Message)" -ForegroundColor Red
}

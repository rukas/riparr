# Test script to check item types in DiscDB

$DiscDBApiUrl = "https://thediscdb.com/graphql/"
$ContentHash = "75B3CA0D188EF777CA1787EC50C323F0"

Write-Host "Querying DiscDB for item types..." -ForegroundColor Cyan

$query = "query { mediaItems(first: 1, where: { releases: { some: { discs: { some: { contentHash: { eq: \`"$ContentHash\`" } } } } } }) { nodes { id title year type releases(first: 1) { nodes { id fullTitle discs(where: { contentHash: { eq: \`"$ContentHash\`" } }) { index format contentHash titles(order: { index: ASC }) { index sourceFile itemType hasItem item { title type } } } } } } } }"

$body = @{
    query = $query
} | ConvertTo-Json -Depth 10

try {
    $response = Invoke-RestMethod -Method Post -Uri $DiscDBApiUrl -ContentType "application/json" -Body $body
    $disc = $response.data.mediaItems.nodes[0].releases.nodes[0].discs[0]

    Write-Host "`nTitle mappings from DiscDB:" -ForegroundColor Cyan
    Write-Host "========================================`n" -ForegroundColor Cyan

    foreach ($title in $disc.titles | Where-Object { $_.hasItem }) {
        Write-Host "Index: $($title.index)" -ForegroundColor Yellow
        Write-Host "  SourceFile: $($title.sourceFile)" -ForegroundColor White
        Write-Host "  ItemType: $($title.itemType)" -ForegroundColor Magenta
        Write-Host "  Item.Title: $($title.item.title)" -ForegroundColor White
        Write-Host "  Item.Type: $($title.item.type)" -ForegroundColor Green
        Write-Host ""
    }
}
catch {
    Write-Host "Error querying DiscDB: $_" -ForegroundColor Red
}

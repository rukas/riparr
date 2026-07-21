using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Riparr.Core.Abstractions;
using Riparr.Core.Models;

namespace Riparr.Infrastructure.Amazon;

/// <summary>
/// Scrapes Amazon for a UPC → ASIN + basic metadata: search for the UPC, pull the first ASIN, then
/// scrape the product page for title / year / release-date / cover, detecting bot/CAPTCHA walls. Returns
/// <c>null</c> on any failure so the resolver keeps degrading.
/// <para>
/// Scraping raw HTML with regex is the most fragile path in the app: Amazon reshuffles its markup
/// without notice, so a stale selector looks identical to "Amazon has nothing". Every failure is logged
/// at a level that distinguishes the two — <c>Debug</c> for a genuine empty result vs <c>Warning</c>
/// when a page was fetched but a selector matched nothing (the scraper is likely broken and its regexes
/// need updating) — so silent degradation is at least visible in the logs.
/// </para>
/// </summary>
public sealed partial class AmazonScraper(HttpClient http, ILogger<AmazonScraper> logger) : IAmazonScraper
{
    public async Task<AmazonMetadata?> LookupByUpcAsync(string upc, CancellationToken ct = default)
    {
        try
        {
            var searchContent = await GetPageAsync($"https://www.amazon.com/s?k={upc}", ct);
            if (NoResults().IsMatch(searchContent))
            {
                logger.LogDebug("Amazon search returned no results for UPC {Upc}.", upc);
                return null;
            }

            var asin = FindAsin(searchContent);
            if (asin is null)
            {
                logger.LogWarning(
                    "Amazon search for UPC {Upc} returned results but no ASIN could be extracted — the search-page selectors are likely stale.",
                    upc);
                return null;
            }

            var productContent = await GetPageAsync($"https://www.amazon.com/dp/{asin}", ct);
            return ScrapeMetadata(asin, productContent);
        }
        catch (OperationCanceledException)
        {
            throw; // caller cancellation is not a scrape failure
        }
        catch (InvalidOperationException ex)
        {
            // Non-200 or a bot/CAPTCHA wall — expected under rate-limiting, but worth surfacing: from a
            // datacenter/Docker IP this is the common case, and a fully-blocked scraper looks like "no match".
            logger.LogWarning(ex, "Amazon lookup for UPC {Upc} was blocked or returned an error.", upc);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Amazon lookup for UPC {Upc} failed unexpectedly.", upc);
            return null;
        }
    }

    public async Task<AmazonMetadata?> LookupByAsinAsync(string asin, CancellationToken ct = default)
    {
        // Direct product-page scrape — skips the UPC search step. Same failure modes and logging as the
        // UPC path so a CAPTCHA wall vs a genuinely dead ASIN stays distinguishable in the logs.
        if (string.IsNullOrWhiteSpace(asin)) return null;
        asin = asin.Trim();

        try
        {
            var productContent = await GetPageAsync($"https://www.amazon.com/dp/{asin}", ct);
            return ScrapeMetadata(asin, productContent);
        }
        catch (OperationCanceledException)
        {
            throw; // caller cancellation is not a scrape failure
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Amazon lookup for ASIN {Asin} was blocked or returned an error.", asin);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Amazon lookup for ASIN {Asin} failed unexpectedly.", asin);
            return null;
        }
    }

    private async Task<string> GetPageAsync(string url, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, ct);
        if (resp.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"Amazon returned HTTP {(int)resp.StatusCode} for {url}");

        var content = await resp.Content.ReadAsStringAsync(ct);
        if (Captcha().IsMatch(content))
            throw new InvalidOperationException("Amazon served a bot/CAPTCHA challenge (request blocked)");
        return content;
    }

    private static string? FindAsin(string content)
    {
        // Prefer the search-result container's data-asin, then fall back to product links.
        if (DataAsin().Match(content) is { Success: true } m) return m.Groups[1].Value;
        if (DpLink().Match(content) is { Success: true } dp) return dp.Groups[1].Value;
        if (GpProductLink().Match(content) is { Success: true } gp) return gp.Groups[1].Value;
        return null;
    }

    private AmazonMetadata ScrapeMetadata(string asin, string content)
    {
        string? title = null;
        var format = "Unknown Format";

        if (ProductTitle().Match(content) is { Success: true } pt)
        {
            var rawTitle = pt.Groups[1].Value.Trim();

            if (Regex.IsMatch(rawTitle, "4K|UHD")) format = "4K UHD";
            else if (rawTitle.Contains("Blu-ray")) format = "Blu-ray";
            else if (rawTitle.Contains("DVD")) format = "DVD";

            title = CleanTitle(rawTitle);
        }
        else if (TitleTag().Match(content) is { Success: true } tt)
        {
            title = tt.Groups[1].Value.Split(':')[0].Trim(); // strip " : Amazon.com..."
        }
        else
        {
            // Neither the product-title span nor even the <title> tag matched — the product-page layout
            // has almost certainly changed. Everything downstream (year, format, cover) keys off the title.
            logger.LogWarning(
                "Amazon product page for ASIN {Asin} matched no title selector — the product-page markup has likely changed.",
                asin);
        }

        int? year = null;
        string? releaseDate = null;

        if (title is not null && YearInTitle().Match(title) is { Success: true } yt)
        {
            year = int.Parse(yt.Groups[1].Value);
        }

        if (year is null && ReleaseDate().Match(content) is { Success: true } rd)
        {
            if (DateTime.TryParseExact(rd.Groups[1].Value, "MMMM d, yyyy",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                year = date.Year;
                releaseDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
        }

        year ??= DateTime.Now.Year;

        var imageUrl = FindImage(content);

        return new AmazonMetadata(asin, title, year, releaseDate, imageUrl, format);
    }

    private static string CleanTitle(string rawTitle)
    {
        var title = rawTitle;
        title = title.Replace("[Blu-ray]", "").Replace("[DVD]", "").Replace("(4K UHD)", "");
        title = BluRayParen().Replace(title, "");
        title = RegionParen().Replace(title, "");
        return title.Trim();
    }

    private static string? FindImage(string content)
    {
        if (LargeImage().Match(content) is { Success: true } li) return li.Groups[1].Value;
        if (DynamicImage().Match(content) is { Success: true } di
            && UrlInJson().Match(di.Groups[1].Value) is { Success: true } u)
        {
            return u.Groups[1].Value;
        }
        return null;
    }

    [GeneratedRegex("No results for|did not match any products")]
    private static partial Regex NoResults();

    [GeneratedRegex("Robot Check|Enter the characters you see below|To discuss automated access|api-services-support@amazon\\.com")]
    private static partial Regex Captcha();

    [GeneratedRegex("data-asin=\"([A-Z0-9]{10})\"")]
    private static partial Regex DataAsin();

    [GeneratedRegex("/dp/([A-Z0-9]{10})")]
    private static partial Regex DpLink();

    [GeneratedRegex("/gp/product/([A-Z0-9]{10})")]
    private static partial Regex GpProductLink();

    [GeneratedRegex("<span id=\"productTitle\"[^>]*>\\s*(.+?)\\s*</span>")]
    private static partial Regex ProductTitle();

    [GeneratedRegex("<title>(.*?)</title>")]
    private static partial Regex TitleTag();

    [GeneratedRegex("\\((\\d{4})\\)")]
    private static partial Regex YearInTitle();

    [GeneratedRegex("Release date.*?<span>\\s*([A-Za-z]+ \\d{1,2}, \\d{4})", RegexOptions.Singleline)]
    private static partial Regex ReleaseDate();

    [GeneratedRegex("\"large\":\"(https://[^\"]+\\.jpg)\"")]
    private static partial Regex LargeImage();

    [GeneratedRegex("data-a-dynamic-image=\"\\{(.*?)\\}\"")]
    private static partial Regex DynamicImage();

    [GeneratedRegex("(https://[^\"]+\\.jpg)")]
    private static partial Regex UrlInJson();

    [GeneratedRegex("\\(Blu-ray.*?\\)")]
    private static partial Regex BluRayParen();

    [GeneratedRegex("\\(Region.*?\\)")]
    private static partial Regex RegionParen();
}

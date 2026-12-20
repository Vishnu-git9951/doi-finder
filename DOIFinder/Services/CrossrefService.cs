using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using DOIFinder.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DOIFinder.Services;

public sealed class CrossrefOptions
{
    public string BaseUrl        { get; set; } = "https://api.crossref.org";
    public int    TimeoutSeconds { get; set; } = 10;
    public int    MaxRetryAttempts { get; set; } = 4;
    public int    DispatchDelayMs  { get; set; } = 300;
    public string UserAgent      { get; set; } = "DOIFinder/1.0 (mailto:admin@example.com)";
    public string MailTo          { get; set; } = "admin@example.com";
}

public sealed class CrossrefService
{
    // Extracts the title: text between the first comma+space and the journal/year marker.
    // Handles: "Author, A., Title of paper. Journal..." and "Author, A. and B., Title..."
    private static readonly Regex TitlePattern = new(
        @"(?:et al\.,?\s*|and\s+[A-Z][^,]+,\s*)(.+?)(?:\.\s+[A-Z][a-z]|\.\s+\d{4})",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    // Extracts the first author surname (before first comma or period)
    private static readonly Regex AuthorPattern = new(
        @"^([A-Z][a-z]+(?:-[A-Z][a-z]+)?)",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    // Extracts 4-digit year
    private static readonly Regex YearPattern = new(
        @"\b(19|20)\d{2}\b",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static readonly SemaphoreSlim _dispatchGate = new(1, 1);
    internal static long _nextDispatchTicks = 0;

    private readonly HttpClient _http;
    private readonly CrossrefOptions _opts;
    private readonly ILogger<CrossrefService> _logger;

    public CrossrefService(HttpClient http, IOptions<CrossrefOptions> options, ILogger<CrossrefService> logger)
    {
        _http   = http;
        _opts   = options.Value;
        _logger = logger;
    }

    public async Task<DoiLookupResult> LookupAsync(string referenceText, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(referenceText))
            return NotFound();

        referenceText = referenceText.Normalize(System.Text.NormalizationForm.FormKC);

        // Build targeted query using title + author — far more reliable than bibliographic
        var (titleQuery, fallbackQuery) = BuildQueries(referenceText);

        await _dispatchGate.WaitAsync(ct);
        string primaryUrl, fallbackUrl;
        try
        {
            var next = Interlocked.Read(ref _nextDispatchTicks);
            var wait = next - DateTimeOffset.UtcNow.Ticks;
            if (wait > 0)
                await Task.Delay(TimeSpan.FromTicks(wait), ct);

            Interlocked.Exchange(ref _nextDispatchTicks,
                DateTimeOffset.UtcNow.Ticks + TimeSpan.FromMilliseconds(_opts.DispatchDelayMs).Ticks);

            primaryUrl  = titleQuery;
            fallbackUrl = fallbackQuery;
        }
        finally { _dispatchGate.Release(); }

        // Try targeted query first
        var result = await QueryAsync(primaryUrl, ct);

        // If not found, fall back to full bibliographic query
        if (result.Status != MatchStatus.Found && !string.IsNullOrEmpty(fallbackUrl))
        {
            await _dispatchGate.WaitAsync(ct);
            try
            {
                var next = Interlocked.Read(ref _nextDispatchTicks);
                var wait = next - DateTimeOffset.UtcNow.Ticks;
                if (wait > 0)
                    await Task.Delay(TimeSpan.FromTicks(wait), ct);

                Interlocked.Exchange(ref _nextDispatchTicks,
                    DateTimeOffset.UtcNow.Ticks + TimeSpan.FromMilliseconds(_opts.DispatchDelayMs).Ticks);
            }
            finally { _dispatchGate.Release(); }

            result = await QueryAsync(fallbackUrl, ct);
        }

        return result;
    }

    /// <summary>
    /// Builds two URLs:
    /// 1. Targeted: query.title + query.author — best for well-formed references
    /// 2. Fallback: query.bibliographic with full text — catches edge cases
    /// </summary>
    private (string primary, string fallback) BuildQueries(string text)
    {
        var baseUrl = _opts.BaseUrl;

        // Extract title — the most discriminating field for Crossref
        var title  = ExtractTitle(text);
        var author = ExtractFirstAuthor(text);
        var year   = YearPattern.Match(text).Value;

        var mailto = $"&mailto={Uri.EscapeDataString(_opts.MailTo)}";

        string primary;
        if (!string.IsNullOrWhiteSpace(title))
        {
            var q = $"query.title={Uri.EscapeDataString(title)}";
            if (!string.IsNullOrWhiteSpace(author))
                q += $"&query.author={Uri.EscapeDataString(author)}";
            primary = $"{baseUrl}/works?{q}&rows=3&sort=score{mailto}";
        }
        else
        {
            // No title extracted — use bibliographic directly as primary
            primary = $"{baseUrl}/works?query.bibliographic={Uri.EscapeDataString(text)}&rows=3&sort=score{mailto}";
            return (primary, string.Empty);
        }

        // Fallback: full bibliographic string (catches cases where title extraction is imperfect)
        var fallback = $"{baseUrl}/works?query.bibliographic={Uri.EscapeDataString(text)}&rows=3&sort=score{mailto}";

        return (primary, fallback);
    }

    private static string ExtractTitle(string text)
    {
        // Pattern: after "et al., " or after second author, grab text up to ". Journal" or ". YYYY"
        // Works for: "Moon, J.R., Y.H. Park, and J.H. Kim, Synthesis and characterization..."
        //            "Jalalvandi, E. and A. Shavandi, Polysuccinimide and its derivatives..."
        //            "Adelnia, H., et al., Poly(aspartic acid) in Biomedical..."

        // Find the title start: after the last author segment before the title
        // Strategy: find the position after "et al., " or after "Surname, I., " pattern
        var etAlIdx = text.IndexOf("et al.,", StringComparison.OrdinalIgnoreCase);
        if (etAlIdx >= 0)
        {
            var titleStart = etAlIdx + "et al.,".Length;
            while (titleStart < text.Length && text[titleStart] == ' ') titleStart++;
            return ExtractTitleFromPosition(text, titleStart);
        }

        // No "et al." — find title after author list
        // Author list ends at the last ", Firstname." before a capital-letter title word
        // Simple heuristic: find the second occurrence of ", " after which text starts with capital
        var commaCount = 0;
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] == ',' && text[i + 1] == ' ')
            {
                commaCount++;
                if (commaCount >= 2)
                {
                    var candidate = text[(i + 2)..].TrimStart();
                    // Title starts with a capital letter and is not an initial (e.g. "A. Shavandi")
                    if (candidate.Length > 0 && char.IsUpper(candidate[0]) &&
                        (candidate.Length < 2 || candidate[1] != '.'))
                    {
                        return ExtractTitleFromPosition(text, i + 2);
                    }
                }
            }
        }

        return string.Empty;
    }

    private static string ExtractTitleFromPosition(string text, int start)
    {
        if (start >= text.Length) return string.Empty;
        var segment = text[start..];

        // Title ends at ". Journal" (capital word after period) or ". YYYY"
        var endMatch = Regex.Match(segment,
            @"\.\s+(?:[A-Z][a-z]|\d{4})",
            RegexOptions.None, TimeSpan.FromSeconds(1));

        var title = endMatch.Success
            ? segment[..endMatch.Index].Trim()
            : segment.Trim();

        // Sanity: title should be at least 10 chars and not look like a journal name
        return title.Length >= 10 ? title : string.Empty;
    }

    private static string ExtractFirstAuthor(string text)
    {
        var m = AuthorPattern.Match(text);
        return m.Success ? m.Groups[1].Value : string.Empty;
    }

    private async Task<DoiLookupResult> QueryAsync(string url, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= _opts.MaxRetryAttempts; attempt++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(_opts.TimeoutSeconds));

            try
            {
                using var response = await _http.GetAsync(url, cts.Token);

                if ((int)response.StatusCode == 429)
                {
                    var backoff = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);
                    _logger.LogWarning("Crossref 429 — backing off {Delay}s", backoff.TotalSeconds);

                    var resumeTicks = (DateTimeOffset.UtcNow + backoff).Ticks;
                    long prev;
                    do { prev = Interlocked.Read(ref _nextDispatchTicks); }
                    while (resumeTicks > prev &&
                           Interlocked.CompareExchange(ref _nextDispatchTicks, resumeTicks, prev) != prev);

                    if (attempt >= _opts.MaxRetryAttempts) return NotFound();
                    await Task.Delay(backoff, ct);
                    continue;
                }

                if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout)
                {
                    if (attempt >= _opts.MaxRetryAttempts) return Failed();
                    await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                    continue;
                }

                if (!response.IsSuccessStatusCode) return NotFound();

                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var doc   = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                var items = doc.RootElement.GetProperty("message").GetProperty("items");

                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("DOI", out var d)) continue;
                    var doi = d.GetString();
                    if (!string.IsNullOrWhiteSpace(doi)) return Found(doi);
                }

                return NotFound();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Crossref timed out (attempt {Attempt})", attempt);
                if (attempt >= _opts.MaxRetryAttempts) return Failed();
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Crossref HTTP error (attempt {Attempt})", attempt);
                if (attempt >= _opts.MaxRetryAttempts) return Failed();
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Crossref invalid JSON");
                return Failed();
            }
        }

        return Failed();
    }

    private static DoiLookupResult Found(string doi) => new() { Doi = doi, Status = MatchStatus.Found };
    private static DoiLookupResult NotFound()        => new() { Doi = null, Status = MatchStatus.NotFound };
    private static DoiLookupResult Failed()          => new() { Doi = null, Status = MatchStatus.Failed };
}

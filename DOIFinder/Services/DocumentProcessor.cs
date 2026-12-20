using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using DOIFinder.Models;

namespace DOIFinder.Services;

public sealed class DocumentProcessor
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly Regex AddInPattern = new(
        @"\bADDIN\s+(?:REFMGR|EN)\.REFLIST\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex WhitespacePattern = new(
        @"\s+", RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex LeadingNumberPattern = new(
        @"^\d+\s*\.?\s*", RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex EmbeddedDoiPattern = new(
        @"(?:(?:https?://(?:dx\.)?doi\.org/)|(?:\bDOI\s*[:\-]\s*))(10\.\d{4,9}/\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex BareDoiPattern = new(
        @"\b(10\.\d{4,9}/\S+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    /// <summary>
    /// Comprehensive Unicode normalisation for text extracted from Word documents.
    /// Handles every variant Word produces: non-breaking hyphens, en/em dashes, soft hyphens,
    /// smart quotes, non-breaking spaces, zero-width chars, ligatures (via FormKC).
    /// Applied once at read time so all downstream code works with clean ASCII-safe text.
    /// </summary>
    private static string NormaliseText(string raw)
    {
        // FormKC: compatibility decomposition + canonical composition.
        // Decomposes ligatures (fi->fi, fl->fl), normalises combining characters, etc.
        var s = raw.Normalize(NormalizationForm.FormKC);

        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            switch (c)
            {
                // Hyphen / dash family -> ASCII hyphen-minus
                case '\u00AD': // soft hyphen
                case '\u2010': // hyphen
                case '\u2011': // non-breaking hyphen
                case '\u2012': // figure dash
                case '\u2013': // en dash
                case '\u2014': // em dash
                case '\u2015': // horizontal bar
                case '\u2212': // minus sign
                case '\uFE58': // small em dash
                case '\uFE63': // small hyphen-minus
                case '\uFF0D': // fullwidth hyphen-minus
                    sb.Append('-');
                    break;

                // Non-breaking / zero-width spaces -> regular space
                case '\u00A0': // non-breaking space
                case '\u202F': // narrow no-break space
                case '\u2009': // thin space
                case '\u200B': // zero-width space
                case '\u200C': // zero-width non-joiner
                case '\u200D': // zero-width joiner
                case '\uFEFF': // BOM / zero-width no-break space
                    sb.Append(' ');
                    break;

                // Smart single quotes -> apostrophe
                case '\u2018': // left single quotation mark
                case '\u2019': // right single quotation mark
                case '\u201A': // single low-9 quotation mark
                case '\u201B': // single high-reversed-9 quotation mark
                case '\u2032': // prime
                case '\u2035': // reversed prime
                    sb.Append('\'');
                    break;

                // Smart double quotes -> straight double quote
                case '\u201C': // left double quotation mark
                case '\u201D': // right double quotation mark
                case '\u201E': // double low-9 quotation mark
                case '\u201F': // double high-reversed-9 quotation mark
                case '\u2033': // double prime
                case '\u2036': // reversed double prime
                    sb.Append('"');
                    break;

                // Ellipsis -> three dots
                case '\u2026':
                    sb.Append("...");
                    break;

                // Tab -> space
                case '\t':
                    sb.Append(' ');
                    break;

                default:
                    sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }

    public IReadOnlyList<Reference> ReadReferences(Stream docxStream)
    {
        var results = new List<Reference>();
        using var doc = WordprocessingDocument.Open(docxStream, false);
        var body = doc.MainDocumentPart!.Document.Body;
        if (body is null) return results;

        var index = 0;
        foreach (var paragraph in body.Descendants<Paragraph>())
        {
            var raw = paragraph.InnerText?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(raw)) continue;

            string text;
            try
            {
                text = NormaliseText(raw);
                text = AddInPattern.Replace(text, string.Empty);
                text = WhitespacePattern.Replace(text, " ");
                text = LeadingNumberPattern.Replace(text, string.Empty);
                text = text.Trim();
            }
            catch (RegexMatchTimeoutException) { continue; }

            if (string.IsNullOrWhiteSpace(text)) continue;

            string? embeddedDoi = null;
            try
            {
                var m = EmbeddedDoiPattern.Match(text);
                if (m.Success)
                {
                    embeddedDoi = m.Groups[1].Value.TrimEnd('.', ',', ';', ')', ']');
                    text = text[..m.Index].TrimEnd(' ', '-', ',', ';');
                }
                else
                {
                    var b = BareDoiPattern.Match(text);
                    if (b.Success)
                    {
                        embeddedDoi = b.Groups[1].Value.TrimEnd('.', ',', ';', ')', ']');
                        text = text[..b.Index].TrimEnd(' ', '-', ',', ';');
                    }
                }
            }
            catch (RegexMatchTimeoutException) { }

            if (string.IsNullOrWhiteSpace(text)) continue;

            results.Add(new Reference
            {
                Index       = index++,
                Text        = text,
                Doi         = embeddedDoi,
                MatchStatus = embeddedDoi is not null ? MatchStatus.Found : MatchStatus.NotFound
            });
        }

        return results;
    }

    public Task WriteOutputAsync(IReadOnlyList<Reference> references, Stream outputStream, CancellationToken ct = default)
    {
        using var doc = WordprocessingDocument.Create(
            outputStream, DocumentFormat.OpenXml.WordprocessingDocumentType.Document, autoSave: false);

        var mainPart = doc.AddMainDocumentPart();
        mainPart.Document = new Document();
        var body = new Body();

        for (var i = 0; i < references.Count; i++)
        {
            var r    = references[i];
            var text = $"{i + 1}. {r.Text.Trim()}";
            if (!string.IsNullOrWhiteSpace(r.Doi))
                text += $" DOI : {r.Doi}";
            body.Append(new Paragraph(new Run(new Text(text))));
        }

        mainPart.Document.Append(body);
        mainPart.Document.Save();
        return Task.CompletedTask;
    }
}

using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

/// <summary>Comma-separated value helpers. Values never contain commas and are de-duplicated case-insensitively.</summary>
public static class Csv
{
    public static List<string> Split(string? csv) =>
        (csv ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static string Join(IEnumerable<string> values) =>
        string.Join(',', values
            .Select(v => v.Replace(",", " ", StringComparison.Ordinal).Trim())
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase));
}

public sealed record Classification(IReadOnlyList<string> Products, IReadOnlyList<string> Versions, IReadOnlyList<string> Tags)
{
    public string ProductsCsv => Csv.Join(Products);
    public string VersionsCsv => Csv.Join(Versions);
    public string TagsCsv => Csv.Join(Tags);
}

/// <summary>
/// Classifies posts by product, release version and topic using the configured keyword lists.
/// Terms are matched case-insensitively as whole words (letters/digits/underscore on either side
/// break a match), so "AcDb" matches "AcDb.Line" but not "AcDbLine"; multi-word terms tolerate any whitespace.
/// </summary>
public sealed class AutodeskClassifier
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private readonly AutodeskPulseOptions _options;
    private readonly IReadOnlyList<(string Product, Regex Pattern)> _products;
    private readonly IReadOnlyList<(string Topic, Regex Pattern)> _topics;
    private readonly Regex? _versions;

    public AutodeskClassifier(IOptions<AutodeskPulseOptions> options) : this(options.Value)
    {
    }

    public AutodeskClassifier(AutodeskPulseOptions options)
    {
        _options = options;
        _products = options.Products
            .Select(p => (p, Terms: options.ProductKeywords.TryGetValue(p, out var terms) ? terms : []))
            .Where(x => x.Terms.Length > 0)
            .Select(x => (x.p, WordPattern(x.Terms)))
            .ToList();
        _topics = options.TopicKeywords.Select(t => (t, WordPattern([t]))).ToList();

        // Configured versions as standalone numbers, excluding ISO/slash dates such as 2025-03-01.
        _versions = options.Versions.Count == 0
            ? null
            : new Regex(
                $@"(?<![\p{{N}}]|\d[-/])({string.Join('|', options.Versions.Select(Regex.Escape))})(?![\p{{N}}]|[-/]\d)",
                Options, RegexTimeout);
    }

    public Classification Classify(string? title, string? summary, string? defaultProductsCsv = null, string? defaultTagsCsv = null)
    {
        var text = $"{title}\n{summary}";

        var products = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (product, pattern) in _products)
        {
            if (IsMatch(pattern, text)) products.Add(product);
        }
        foreach (var inherited in Csv.Split(defaultProductsCsv))
        {
            products.Add(_options.CanonicalProduct(inherited) ?? inherited);
        }
        if (products.Count == 0)
        {
            products.Add(AutodeskPulseOptions.GeneralProduct);
        }

        var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_versions is not null)
        {
            try
            {
                foreach (Match m in _versions.Matches(text)) versions.Add(m.Groups[1].Value);
            }
            catch (RegexMatchTimeoutException)
            {
                // Pathological input: keep whatever matched so far.
            }
        }

        var tags = _topics.Where(t => IsMatch(t.Pattern, text)).Select(t => t.Topic).ToList();
        tags.AddRange(Csv.Split(defaultTagsCsv));

        var productOrder = _options.Products.ToList();
        return new Classification(
            products.OrderBy(p => productOrder.FindIndex(o => o.Equals(p, StringComparison.OrdinalIgnoreCase)) is var i && i >= 0 ? i : int.MaxValue).ToList(),
            _options.Versions.Where(versions.Contains).ToList(),
            tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// True when the text itself names a configured product or topic keyword (ignoring a source's default
    /// products and the General fallback). Used to judge whether discovered content is on-topic.
    /// </summary>
    public bool MentionsKeywords(string? title, string? summary)
    {
        var text = $"{title}\n{summary}";
        return _products.Any(p => IsMatch(p.Pattern, text)) || _topics.Any(t => IsMatch(t.Pattern, text));
    }

    /// <summary>Products named in the text, without the General fallback.</summary>
    public IReadOnlyList<string> DetectProducts(string? text) =>
        _products.Where(p => IsMatch(p.Pattern, text ?? string.Empty)).Select(p => p.Product).ToList();

    private static Regex WordPattern(IEnumerable<string> terms)
    {
        var alternatives = terms
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => string.Join(@"\s+", t.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)));
        return new Regex($@"(?<![\p{{L}}\p{{N}}_])(?:{string.Join('|', alternatives)})(?![\p{{L}}\p{{N}}_])", Options, RegexTimeout);
    }

    private static bool IsMatch(Regex pattern, string text)
    {
        try
        {
            return pattern.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}

using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Recipes;

/// <summary>One Wiby search: the query and page asked for, the hits, and the failure if there was one.</summary>
public sealed record WibySearchOutcome(string Query, int Page, IReadOnlyList<MarginaliaResult> Results, bool Succeeded, int? StatusCode, string? Error);

/// <summary>
/// Keyless fallback for web discovery: <c>GET {WibyBaseUrl}/json/?q={query}&amp;p={page}</c> on Wiby, a search engine for
/// small, simple, non-commercial pages. Used only when Marginalia is rate limited, fails, or returns nothing usable
/// (<c>DeepRecipes:Discovery:WibyFallbackEnabled</c>). The request goes through <see cref="ResilientHttpFetcher"/>
/// (SSRF checks, size and time limits); every hit then goes through the same SafeUrlValidator, robots.txt,
/// extraction and ranking path as a Marginalia hit.
/// </summary>
public sealed class WibyDiscoveryService(ResilientHttpFetcher fetcher, IOptions<DeepRecipesOptions> options, ILogger<WibyDiscoveryService> logger)
{
    public const int MaxPage = 50;
    public const long MaxResponseBytes = 512 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly MarginaliaDiscoveryOptions _options = options.Value.Discovery;

    public bool Enabled => _options.WibyFallbackEnabled;

    public string BuildUrl(string query, int page) =>
        $"{_options.WibyBaseUrl}/json/?q={Uri.EscapeDataString(query)}&p={Math.Clamp(page, 1, MaxPage)}";

    public async Task<WibySearchOutcome> SearchAsync(string query, int page, CancellationToken ct)
    {
        page = Math.Clamp(page, 1, MaxPage);
        var result = await fetcher.FetchAsync(new FetchRequest(BuildUrl(query, page))
        {
            Accept = "application/json",
            MaxResponseBytes = MaxResponseBytes,
            Timeout = RequestTimeout,
        }, ct);
        if (!result.IsSuccess || result.Body is null)
        {
            var error = "Wiby search failed: " + MarginaliaDiscoveryService.DescribeFailure(result.StatusCode, result.Body, result.Error ?? result.Outcome.ToString());
            logger.LogInformation("{Error}", error);
            return new WibySearchOutcome(query, page, [], false, result.StatusCode, error);
        }
        return new WibySearchOutcome(query, page, Parse(result.Body), true, result.StatusCode, null);
    }

    /// <summary>
    /// Reads the top-level array of <c>{ "URL", "Title", "Snippet" }</c> objects, tolerating missing, null or mistyped
    /// fields. Entries without an absolute http(s) URL are dropped, duplicates kept once; invalid JSON yields no hits.
    /// </summary>
    public static IReadOnlyList<MarginaliaResult> Parse(byte[] json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }
            var parsed = new List<MarginaliaResult>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || Text(item, "URL") is not { } raw
                    || !Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    continue;
                }
                var url = RecipeExtractor.WithoutFragment(uri);
                if (seen.Add(url))
                {
                    parsed.Add(new MarginaliaResult(url, Text(item, "Title") ?? url, Text(item, "Snippet")));
                }
            }
            return parsed;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString()?.Trim() is { Length: > 0 } text
            ? text
            : null;
}

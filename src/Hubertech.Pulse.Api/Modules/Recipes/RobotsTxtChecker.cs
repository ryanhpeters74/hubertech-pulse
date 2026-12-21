using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;

namespace Hubertech.Pulse.Api.Modules.Recipes;

/// <summary>
/// Parsed robots.txt rules for one user agent (RFC 9309): the groups naming our product token if any, else the
/// <c>*</c> groups. The longest matching pattern wins; on a tie <c>Allow</c> wins. <c>*</c> and a trailing <c>$</c> are supported.
/// </summary>
public sealed class RobotsRules
{
    public static readonly RobotsRules AllowAll = new([]);
    public static readonly RobotsRules DisallowAll = new([new Rule("/", Allow: false, Regex: null)]);

    private const int MaxRules = 2000;
    private readonly IReadOnlyList<Rule> _rules;

    private RobotsRules(IReadOnlyList<Rule> rules) => _rules = rules;

    public int RuleCount => _rules.Count;

    public static RobotsRules Parse(string content, string productToken)
    {
        var groups = new List<(List<string> Agents, List<Rule> Rules)>();
        (List<string> Agents, List<Rule> Rules)? current = null;
        var lastWasAgent = false;

        foreach (var rawLine in content.Split('\n'))
        {
            var hash = rawLine.IndexOf('#');
            var line = (hash >= 0 ? rawLine[..hash] : rawLine).Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();
            if (key == "user-agent")
            {
                if (current is null || !lastWasAgent)
                {
                    current = ([], []);
                    groups.Add(current.Value);
                }
                current.Value.Agents.Add(value.ToLowerInvariant());
                lastWasAgent = true;
                continue;
            }

            lastWasAgent = false;
            if (current is null || (key != "allow" && key != "disallow") || value.Length == 0 || current.Value.Rules.Count >= MaxRules)
            {
                continue; // Empty "Disallow:" means allow everything; unknown keys (Sitemap, Crawl-delay) are ignored.
            }
            current.Value.Rules.Add(new Rule(value, key == "allow", ToRegex(value)));
        }

        var token = productToken.ToLowerInvariant();
        var mine = groups.Where(g => g.Agents.Any(a => a == token || a.StartsWith(token + "/", StringComparison.Ordinal))).ToList();
        var chosen = mine.Count > 0 ? mine : groups.Where(g => g.Agents.Contains("*")).ToList();
        return new RobotsRules(chosen.SelectMany(g => g.Rules).ToList());
    }

    public bool IsAllowed(Uri uri)
    {
        var path = uri.PathAndQuery;
        if (path.Equals("/robots.txt", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        Rule? best = null;
        foreach (var rule in _rules)
        {
            if (!rule.Matches(path))
            {
                continue;
            }
            if (best is null || rule.Pattern.Length > best.Pattern.Length || (rule.Pattern.Length == best.Pattern.Length && rule.Allow))
            {
                best = rule;
            }
        }
        return best?.Allow ?? true;
    }

    private static Regex ToRegex(string pattern)
    {
        var anchored = pattern.EndsWith('$');
        var body = anchored ? pattern[..^1] : pattern;
        var escaped = Regex.Escape(body).Replace(@"\*", ".*");
        return new Regex("^" + escaped + (anchored ? "$" : string.Empty),
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    }

    private sealed record Rule(string Pattern, bool Allow, Regex? Regex)
    {
        public bool Matches(string path)
        {
            if (Regex is null)
            {
                return path.StartsWith(Pattern, StringComparison.Ordinal);
            }
            try
            {
                return Regex.IsMatch(path);
            }
            catch (RegexMatchTimeoutException)
            {
                return !Allow; // Pathological pattern: fail closed for Disallow, open for Allow.
            }
        }
    }
}

/// <summary>
/// Fetches and caches <c>/robots.txt</c> per origin for 24 hours. A missing file (4xx) allows everything;
/// a server error or unreachable host disallows the origin for a short while (RFC 9309 §2.3.1.4).
/// </summary>
public sealed class RobotsTxtChecker(RecipeFetcher fetcher, TimeProvider timeProvider, ILogger<RobotsTxtChecker> logger)
{
    public const int MaxBytes = 512 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);
    public static readonly TimeSpan ErrorCacheDuration = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresUtc, RobotsRules Rules)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<bool> IsAllowedAsync(Uri uri, CancellationToken ct) => (await GetRulesAsync(uri, ct)).IsAllowed(uri);

    public async Task<RobotsRules> GetRulesAsync(Uri uri, CancellationToken ct)
    {
        var origin = uri.GetLeftPart(UriPartial.Authority);
        if (TryGetCached(origin) is { } cached)
        {
            return cached;
        }

        var gate = _locks.GetOrAdd(origin, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (TryGetCached(origin) is { } fresh)
            {
                return fresh;
            }

            var (rules, lifetime) = await FetchRulesAsync(new Uri(origin + "/robots.txt"), ct);
            _cache[origin] = (timeProvider.GetUtcNow() + lifetime, rules);
            return rules;
        }
        finally
        {
            gate.Release();
        }
    }

    private RobotsRules? TryGetCached(string origin) =>
        _cache.TryGetValue(origin, out var entry) && entry.ExpiresUtc > timeProvider.GetUtcNow() ? entry.Rules : null;

    private async Task<(RobotsRules Rules, TimeSpan Lifetime)> FetchRulesAsync(Uri robotsUri, CancellationToken ct)
    {
        try
        {
            var response = await fetcher.FetchAsync(RecipeFetcher.RobotsClientName, robotsUri, MaxBytes, Timeout, "text/plain, */*;q=0.5", ct);
            if (response.IsSuccess)
            {
                return (RobotsRules.Parse(response.DecodeText(), RecipeFetcher.RobotsProductToken), CacheDuration);
            }
            if ((int)response.StatusCode is >= 400 and < 500 && response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                return (RobotsRules.AllowAll, CacheDuration);
            }
            logger.LogInformation("robots.txt at {Url} returned {Status}; treating the site as disallowed for now", robotsUri, (int)response.StatusCode);
            return (RobotsRules.DisallowAll, ErrorCacheDuration);
        }
        catch (CrawlFetchException ex)
        {
            logger.LogInformation("robots.txt at {Url} unavailable ({Error}); treating the site as disallowed for now", robotsUri, ex.Message);
            return (RobotsRules.DisallowAll, ErrorCacheDuration);
        }
    }
}

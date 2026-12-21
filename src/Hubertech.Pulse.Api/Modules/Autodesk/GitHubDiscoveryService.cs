using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Autodesk;

public sealed record GitHubDiscoveryResult(int QueriesRun, int ReposSeen, int CandidatesAdded, bool RateLimited, IReadOnlyList<string> Errors)
{
    public static readonly GitHubDiscoveryResult Skipped = new(0, 0, 0, false, []);
}

public sealed record GitHubRepo(string FullName, string HtmlUrl, string? Description, bool Fork, bool Archived, IReadOnlyList<string> Topics);

/// <summary>
/// Finds Autodesk-related repositories with GitHub's repository search and registers each one's
/// <c>https://github.com/{owner}/{repo}/releases.atom</c> as a <see cref="SourceLifecycleState.Candidate"/>. Release
/// polling then goes through the public Atom feed, which costs no REST API quota.
/// <list type="bullet">
/// <item>Search is rate-limited to 10 requests/minute without a token (30 with one): calls are spaced at least 7 s
/// apart (2 s with a token), and a 403/429, <c>Retry-After</c> or exhausted <c>X-RateLimit-Remaining</c> stops the run
/// and pauses search until the reset time. The next run resumes with the query that was not answered.</item>
/// <item>Forks, archived repositories and repositories whose name, description and topics name no configured
/// product/topic keyword are ignored. Sources the user deleted are never re-added.</item>
/// </list>
/// </summary>
public sealed partial class GitHubDiscoveryService(
    IServiceScopeFactory scopeFactory,
    ResilientHttpFetcher fetcher,
    AutodeskClassifier classifier,
    DiscoveryThrottle throttle,
    IOptions<AutodeskPulseOptions> options,
    TimeProvider timeProvider,
    ILogger<GitHubDiscoveryService> logger)
{
    public const string SearchEndpoint = "https://api.github.com/search/repositories";
    public const int MinUnauthenticatedDelaySeconds = 7;

    public static string SearchUrl(string query, int perPage) =>
        $"{SearchEndpoint}?q={Uri.EscapeDataString(query)}&per_page={Math.Clamp(perPage, 1, 100)}";

    public static string ReleasesAtomUrl(string fullName) => $"https://github.com/{fullName}/releases.atom";

    public TimeSpan DelayBetweenSearches
    {
        get
        {
            var o = options.Value.GitHub;
            return string.IsNullOrWhiteSpace(o.Token)
                ? TimeSpan.FromSeconds(Math.Max(MinUnauthenticatedDelaySeconds, o.UnauthenticatedDelaySeconds))
                : TimeSpan.FromSeconds(Math.Max(1, o.AuthenticatedDelaySeconds));
        }
    }

    public async Task<GitHubDiscoveryResult> RunAsync(Action<int>? onCandidates, CancellationToken ct)
    {
        var o = options.Value.GitHub;
        var queries = o.SearchQueries.Select(q => q.Trim()).Where(q => q.Length > 0).ToList();
        if (!o.Enabled || queries.Count == 0)
        {
            return GitHubDiscoveryResult.Skipped;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var now = timeProvider.GetUtcNow();
        if (await AutodeskSettings.GetTimeAsync(db, AutodeskSettings.GitHubBackoffUntil, ct) is { } until && until > now)
        {
            logger.LogInformation("GitHub search paused until {Until:u}", until);
            return GitHubDiscoveryResult.Skipped with { RateLimited = true };
        }

        var start = int.TryParse(await AutodeskSettings.GetAsync(db, AutodeskSettings.GitHubNextQueryIndex, ct),
            NumberStyles.None, CultureInfo.InvariantCulture, out var saved) ? saved % queries.Count : 0;
        var headers = new Dictionary<string, string>
        {
            ["X-GitHub-Api-Version"] = "2022-11-28",
        };
        if (!string.IsNullOrWhiteSpace(o.Token))
        {
            headers["Authorization"] = $"Bearer {o.Token.Trim()}";
        }

        int run = 0, seen = 0, added = 0;
        var rateLimited = false;
        var errors = new List<string>();

        for (var i = 0; i < queries.Count && added < o.MaxCandidatesPerRun; i++)
        {
            if (i > 0)
            {
                await throttle.DelayAsync(DelayBetweenSearches, ct);
            }

            var query = queries[(start + i) % queries.Count];
            var fetch = await fetcher.FetchAsync(new FetchRequest(SearchUrl(query, o.PerPage))
            {
                ClientName = AutodeskFeedSyncService.HttpClientName,
                Accept = "application/vnd.github+json",
                Headers = headers,
                MaxResponseBytes = AutodeskFeedSyncService.MaxResponseBytes,
                Timeout = AutodeskFeedSyncService.RequestTimeout,
            }, ct);
            now = timeProvider.GetUtcNow();

            if (fetch.StatusCode is 403 or 429)
            {
                await PauseAsync(db, now + (fetch.RetryAfter ?? UntilReset(fetch, now) ?? TimeSpan.FromMinutes(1)), ct);
                rateLimited = true;
                break; // This query was not answered: the next run starts with it.
            }

            run++;
            if (!fetch.IsSuccess || fetch.Body is null)
            {
                errors.Add($"\"{query}\": {fetch.Error}");
                continue;
            }

            IReadOnlyList<GitHubRepo> repos;
            try
            {
                repos = ParseSearch(fetch.Body);
            }
            catch (JsonException ex)
            {
                errors.Add($"\"{query}\": invalid JSON ({ex.Message})");
                continue;
            }

            seen += repos.Count;
            foreach (var repo in repos)
            {
                if (added >= o.MaxCandidatesPerRun) break;
                if (!IsRelevant(repo)) continue;

                var products = classifier.DetectProducts(RepoText(repo));
                var candidate = await AutodeskSourceRegistry.AddCandidateAsync(
                    db, $"{repo.FullName} releases", ReleasesAtomUrl(repo.FullName), DiscoveryChannel.GitHubSearch,
                    AutodeskOriginChannel.GitHubReleasesAtom, $"https://github.com/{repo.FullName}", Csv.Join(products), now, ct);
                if (candidate is not null)
                {
                    added++;
                    onCandidates?.Invoke(1);
                }
            }

            if (fetch.Header("X-RateLimit-Remaining") is { } remaining && remaining.Trim() == "0")
            {
                await PauseAsync(db, now + (UntilReset(fetch, now) ?? TimeSpan.FromMinutes(1)), ct);
                rateLimited = true;
                break;
            }
        }

        await AutodeskSettings.SetAsync(db, AutodeskSettings.GitHubNextQueryIndex,
            ((start + run) % queries.Count).ToString(CultureInfo.InvariantCulture), timeProvider.GetUtcNow(), ct);
        return new GitHubDiscoveryResult(run, seen, added, rateLimited, errors);
    }

    /// <summary>Not a fork, not archived, and names a configured product/topic keyword.</summary>
    public bool IsRelevant(GitHubRepo repo) =>
        !repo.Fork && !repo.Archived && classifier.MentionsKeywords(RepoText(repo), null);

    /// <summary>Name split on separators and camel case ("RevitTemplates" → "Revit Templates"), description and topics.</summary>
    public static string RepoText(GitHubRepo repo)
    {
        var name = repo.FullName.Split('/').Last();
        var words = CamelBoundary().Replace(name, " ").Replace('-', ' ').Replace('_', ' ').Replace('.', ' ');
        return string.Join(' ', words, repo.Description, string.Join(' ', repo.Topics.Select(t => t.Replace('-', ' '))));
    }

    public static IReadOnlyList<GitHubRepo> ParseSearch(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var repos = new List<GitHubRepo>();
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return repos;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("full_name", out var fn) && fn.GetString() is { } fullName
                && FullNamePattern().IsMatch(fullName))
            {
                repos.Add(new GitHubRepo(
                    fullName,
                    item.TryGetProperty("html_url", out var h) ? h.GetString() ?? string.Empty : string.Empty,
                    item.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null,
                    item.TryGetProperty("fork", out var f) && f.ValueKind == JsonValueKind.True,
                    item.TryGetProperty("archived", out var a) && a.ValueKind == JsonValueKind.True,
                    item.TryGetProperty("topics", out var t) && t.ValueKind == JsonValueKind.Array
                        ? t.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(x => x.Length > 0).ToList()
                        : []));
            }
        }
        return repos;
    }

    private static TimeSpan? UntilReset(FetchResult fetch, DateTimeOffset now) =>
        fetch.Header("X-RateLimit-Reset") is { } reset
        && long.TryParse(reset.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
        && DateTimeOffset.FromUnixTimeSeconds(epoch) - now is var wait && wait > TimeSpan.Zero
            ? wait
            : null;

    private async Task PauseAsync(PulseDbContext db, DateTimeOffset until, CancellationToken ct)
    {
        logger.LogInformation("GitHub search rate limit reached; paused until {Until:u}", until);
        await AutodeskSettings.SetTimeAsync(db, AutodeskSettings.GitHubBackoffUntil, until, timeProvider.GetUtcNow(), ct);
    }

    [GeneratedRegex(@"(?<=\p{Ll})(?=\p{Lu})")]
    private static partial Regex CamelBoundary();

    // owner/repo with GitHub's allowed characters only, so the derived feed URL is always well-formed.
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex FullNamePattern();
}

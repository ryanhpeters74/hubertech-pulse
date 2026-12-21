using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security;
using System.Text;
using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Modules.Recipes;
using Hubertech.Pulse.Api.Persistence;
using Hubertech.Pulse.Tests.Autodesk;
using Hubertech.Pulse.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests.Discovery;

/// <summary>Records requested delays instead of sleeping, so throttling is asserted without slowing the suite.</summary>
public sealed class RecordingThrottle() : DiscoveryThrottle(TimeProvider.System)
{
    public List<TimeSpan> Delays { get; } = [];

    public override Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        Delays.Add(delay);
        return Task.CompletedTask;
    }
}

/// <summary>Shared host and payload builders. Every outbound client is wired to the scripted handler.</summary>
internal static class DiscoveryHost
{
    public static PulseApiFactory Create(
        FakeFeedHandler handler, Dictionary<string, string?>? settings = null, RecordingThrottle? throttle = null,
        string? connectionString = null) => new()
    {
        ConnectionString = connectionString,
        Settings = settings ?? [],
        ConfigureServices = services =>
        {
            services.AddHttpClient(AutodeskFeedSyncService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient(ResilientHttpFetcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient(RecipeFetcher.RobotsClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddSingleton(DiscoveryKit.Validator());
            services.AddSingleton(new HostRequestThrottle(TimeProvider.System, TimeSpan.Zero));
            services.AddSingleton<DiscoveryThrottle>(throttle ?? new RecordingThrottle());
        },
    };

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK, bool gzip = false)
    {
        var bytes = gzip ? DiscoveryKit.Gzip(json) : Encoding.UTF8.GetBytes(json);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        if (gzip) content.Headers.ContentEncoding.Add("gzip");
        return new HttpResponseMessage(status) { Content = content };
    }

    public static HttpResponseMessage Html(string html) =>
        new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    /// <summary>An Atom feed (GitHub releases style); each entry is (id, title, content).</summary>
    public static string Atom(params (string Id, string Title, string Content)[] entries)
    {
        var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><feed xmlns="http://www.w3.org/2005/Atom"><title>Release notes</title>""");
        var updated = DateTimeOffset.UtcNow.AddDays(-1).ToString("O");
        foreach (var (id, title, content) in entries)
        {
            sb.Append("<entry><id>").Append(SecurityElement.Escape(id)).Append("</id>")
              .Append("<title>").Append(SecurityElement.Escape(title)).Append("</title>")
              .Append("<updated>").Append(updated).Append("</updated>")
              .Append("<link rel=\"alternate\" type=\"text/html\" href=\"https://github.com/acme/tool/releases/tag/").Append(Uri.EscapeDataString(id)).Append("\"/>")
              .Append("<content type=\"html\">").Append(SecurityElement.Escape(content)).Append("</content></entry>");
        }
        return sb.Append("</feed>").ToString();
    }

    /// <summary>RSS with recent dates; each item is (guid, title, description).</summary>
    public static string Rss(params (string Guid, string Title, string Description)[] items) =>
        AutodeskTestHost.Rss(items.Select(i => (i.Guid, i.Title, i.Description, (string?)DateTimeOffset.UtcNow.AddDays(-2).ToString("r"))).ToArray());

    public static async Task<Guid> AddAsync(
        this PulseApiFactory factory, Action<AutodeskFeedSource> configure)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var source = new AutodeskFeedSource { Id = Guid.CreateVersion7(), Name = "Source", FeedUrl = "https://example.com/feed", Kind = FeedSourceKinds.RssAtom };
        configure(source);
        source.FeedUrl = new Uri(source.FeedUrl).AbsoluteUri;
        db.AutodeskFeedSources.Add(source);
        await db.SaveChangesAsync();
        return source.Id;
    }

    public static Task<AutodeskFeedSource> SourceAsync(this PulseApiFactory factory, Guid id) =>
        factory.WithDbAsync(db => db.AutodeskFeedSources.AsNoTracking().SingleAsync(s => s.Id == id));
}

/// <summary>Stack Overflow questions via the Stack Exchange API: gzip, quota and backoff handling.</summary>
public class StackExchangeSyncTests
{
    private const string RevitUrl = "https://api.stackexchange.com/2.3/questions?tagged=revit-api&site=stackoverflow&order=desc&pagesize=30&filter=withbody";
    private const string AutoCadUrl = "https://api.stackexchange.com/2.3/questions?tagged=autocad&site=stackoverflow&order=desc&pagesize=30&filter=withbody";

    private static Dictionary<string, string?> Settings(string? apiKey = null) => new()
    {
        ["AutodeskPulse:StackExchange:Enabled"] = "true",
        ["AutodeskPulse:StackExchange:Tags:0"] = "revit-api",
        ["AutodeskPulse:StackExchange:Tags:1"] = "autocad",
        ["AutodeskPulse:StackExchange:ApiKey"] = apiKey ?? string.Empty,
        // Configuration arrays merge by index with appsettings.json: blank out the shipped tags beyond ours.
        ["AutodeskPulse:StackExchange:Tags:2"] = "",
        ["AutodeskPulse:StackExchange:Tags:3"] = "",
        ["AutodeskPulse:StackExchange:Tags:4"] = "",
        ["AutodeskPulse:StackExchange:Tags:5"] = "",
        ["AutodeskPulse:StackExchange:Tags:6"] = "",
        ["AutodeskPulse:StackExchange:Tags:7"] = "",
    };

    private static string Page(long id, string title, int quota = 250, int? backoff = null)
    {
        var created = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds();
        var question =
            "{\"question_id\":" + id + ",\"title\":\"" + title + "\",\"link\":\"https://stackoverflow.com/questions/" + id + "/q\","
            + "\"body\":\"<p>Using <code>FilteredElementCollector</code> in Revit 2026 &amp; later</p>\",\"score\":7,\"answer_count\":2,"
            + "\"is_answered\":true,\"creation_date\":" + created + ",\"owner\":{\"display_name\":\"Dev &amp; Co\"}}";
        return "{\"items\":[" + question + "],\"has_more\":false,\"quota_max\":300,\"quota_remaining\":" + quota
            + (backoff is { } b ? ",\"backoff\":" + b : "") + "}";
    }

    [Fact]
    public async Task Gzipped_questions_are_parsed_into_the_unified_feed_with_vote_and_answer_counts()
    {
        var handler = new FakeFeedHandler()
            .Respond(RevitUrl + "&key=s3cret", _ => DiscoveryHost.Json(Page(101, "Collect walls with the &quot;Revit API&quot;"), gzip: true))
            .Respond(AutoCadUrl + "&key=s3cret", _ => DiscoveryHost.Json(Page(202, "AutoCAD .NET jig"), gzip: true));
        await using var factory = DiscoveryHost.Create(handler, Settings("s3cret"));
        var se = factory.Services.GetRequiredService<StackExchangeSyncService>();

        var result = await se.RunAsync(null, null, CancellationToken.None);

        Assert.Equal(2, result.TagsQueried);
        Assert.Equal(2, result.Inserted);
        Assert.Equal(250, result.QuotaRemaining);
        var item = await factory.WithDbAsync(db => db.AutodeskItems.Include(i => i.FeedSource).SingleAsync(i => i.ExternalId == "so:101"));
        Assert.Equal("Collect walls with the \"Revit API\"", item.Title);
        Assert.Equal("Using FilteredElementCollector in Revit 2026 & later", item.SummaryText);
        Assert.Equal("Dev & Co", item.Author);
        Assert.Equal((7, 2, true), (item.ScoreOrVotes, item.AnswerCount, item.IsAnswered));
        Assert.Contains("Revit", item.DetectedProductsCsv);
        Assert.Contains("2026", item.DetectedVersionsCsv);

        var source = item.FeedSource!;
        Assert.Equal(FeedSourceKinds.StackExchange, source.Kind);
        Assert.Equal(AutodeskOriginChannel.StackExchangeApi, source.OriginChannel);
        Assert.Equal(DiscoveryChannel.StackExchange, source.DiscoveredVia);
        Assert.DoesNotContain("s3cret", source.FeedUrl);
        Assert.DoesNotContain(await factory.WithDbAsync(db => db.AutodeskFeedSources.Select(s => s.FeedUrl).ToListAsync()), u => u.Contains("key="));

        var client = factory.CreateClient();
        var page = await client.GetFromJsonAsync<JsonElement>("/api/autodesk/items?channel=stackoverflow");
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        var dto = page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("title").GetString()!.StartsWith("Collect"));
        Assert.Equal("stackoverflow", dto.GetProperty("channel").GetString());
        Assert.Equal(7, dto.GetProperty("scoreOrVotes").GetInt32());
        Assert.Equal(2, dto.GetProperty("answerCount").GetInt32());
        Assert.True(dto.GetProperty("isAnswered").GetBoolean());
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>("/api/autodesk/items?channel=github")).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/autodesk/items?channel=myspace")).StatusCode);

        var discovery = await client.GetStringAsync("/api/autodesk/discovery");
        Assert.DoesNotContain("s3cret", discovery);
        Assert.Contains("\"stackExchangeKeyConfigured\":true", discovery);
    }

    [Fact]
    public async Task Refreshing_updates_vote_counts_without_duplicating_questions()
    {
        var votes = 1;
        var handler = new FakeFeedHandler()
            .Respond(RevitUrl, _ => DiscoveryHost.Json(Page(101, "Revit API question").Replace("\"score\":7", $"\"score\":{votes}")))
            .Respond(AutoCadUrl, _ => DiscoveryHost.Json(Page(101, "Revit API question")));
        await using var factory = DiscoveryHost.Create(handler, Settings());
        var se = factory.Services.GetRequiredService<StackExchangeSyncService>();

        var first = await se.RunAsync(null, null, CancellationToken.None);
        votes = 9;
        await factory.WithDbAsync(db => db.AutodeskFeedSources.ExecuteUpdateAsync(s => s.SetProperty(x => x.NextRetryUtc, (DateTimeOffset?)null)));
        var second = await se.RunAsync(null, null, CancellationToken.None);

        Assert.Equal(1, first.Inserted); // The same question under the second tag is stored once.
        Assert.Equal(0, second.Inserted);
        Assert.Equal(1, second.Updated);
        Assert.Equal(9, await factory.WithDbAsync(db => db.AutodeskItems.Select(i => i.ScoreOrVotes).SingleAsync()));
    }

    [Fact]
    public async Task Low_quota_stops_the_run_and_pauses_until_the_next_utc_day()
    {
        var handler = new FakeFeedHandler()
            .Respond(RevitUrl, _ => DiscoveryHost.Json(Page(101, "Revit question", quota: 12), gzip: true))
            .Respond(AutoCadUrl, _ => DiscoveryHost.Json(Page(202, "AutoCAD question")));
        await using var factory = DiscoveryHost.Create(handler, Settings());
        var se = factory.Services.GetRequiredService<StackExchangeSyncService>();

        var result = await se.RunAsync(null, null, CancellationToken.None);
        var again = await se.RunAsync(null, null, CancellationToken.None);

        Assert.True(result.StoppedForQuota);
        Assert.Equal(1, result.Inserted);
        Assert.Equal([RevitUrl], handler.RequestedUrls);
        Assert.True(again.StoppedForBackoff);
        Assert.Equal(0, again.TagsQueried);
        var until = await factory.WithDbAsync(db => AutodeskSettings.GetTimeAsync(db, AutodeskSettings.StackExchangeBackoffUntil, CancellationToken.None));
        Assert.Equal(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(1), until!.Value.UtcDateTime);
    }

    [Fact]
    public async Task A_backoff_field_stops_the_run_and_is_honoured_by_later_runs()
    {
        var handler = new FakeFeedHandler()
            .Respond(RevitUrl, _ => DiscoveryHost.Json(Page(101, "Revit question", backoff: 120)))
            .Respond(AutoCadUrl, _ => DiscoveryHost.Json(Page(202, "AutoCAD question")));
        await using var factory = DiscoveryHost.Create(handler, Settings());
        var se = factory.Services.GetRequiredService<StackExchangeSyncService>();

        var result = await se.RunAsync(null, null, CancellationToken.None);
        var again = await se.RunAsync(null, null, CancellationToken.None);

        Assert.True(result.StoppedForBackoff);
        Assert.Equal(1, result.Inserted); // The page that carried the backoff is still kept.
        Assert.Equal([RevitUrl], handler.RequestedUrls);
        Assert.Equal(0, again.TagsQueried);
        var until = await factory.WithDbAsync(db => AutodeskSettings.GetTimeAsync(db, AutodeskSettings.StackExchangeBackoffUntil, CancellationToken.None));
        Assert.InRange(until!.Value - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(121));
    }

    [Fact]
    public async Task A_throttle_violation_error_pauses_for_the_seconds_the_api_names()
    {
        var handler = new FakeFeedHandler()
            .Respond(RevitUrl, _ => DiscoveryHost.Json(
                """{"error_id":502,"error_message":"too many requests from this IP, more requests available in 3600 seconds","error_name":"throttle_violation"}""",
                HttpStatusCode.BadRequest))
            .Respond(AutoCadUrl, _ => DiscoveryHost.Json(Page(202, "AutoCAD question")));
        await using var factory = DiscoveryHost.Create(handler, Settings());
        var se = factory.Services.GetRequiredService<StackExchangeSyncService>();

        var result = await se.RunAsync(null, null, CancellationToken.None);

        Assert.True(result.StoppedForBackoff);
        Assert.Contains(result.Errors, e => e.Contains("502"));
        Assert.Equal([RevitUrl], handler.RequestedUrls);
        var until = await factory.WithDbAsync(db => AutodeskSettings.GetTimeAsync(db, AutodeskSettings.StackExchangeBackoffUntil, CancellationToken.None));
        Assert.InRange(until!.Value - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
    }

    [Fact]
    public void Parsing_skips_questions_without_a_usable_link()
    {
        var page = StackExchangeSyncService.Parse(Encoding.UTF8.GetBytes(
            """{"items":[{"question_id":1,"title":"ok","link":"https://stackoverflow.com/q/1"},{"question_id":2,"title":"bad","link":"javascript:alert(1)"},{"title":"no id"}],"quota_remaining":5}"""));

        Assert.Equal(["so:1"], page.Questions.Select(q => q.ExternalId));
        Assert.Equal(5, page.QuotaRemaining);
    }
}

/// <summary>GitHub repository search → releases.atom candidates, with throttling and promotion.</summary>
public class GitHubDiscoveryTests
{
    private const string Q1 = "https://api.github.com/search/repositories?q=revit%20api%20addin&per_page=20";
    private const string Q2 = "https://api.github.com/search/repositories?q=civil%203d%20api&per_page=20";

    private static Dictionary<string, string?> Settings(string? token = null) => new()
    {
        ["AutodeskPulse:GitHub:Enabled"] = "true",
        ["AutodeskPulse:GitHub:Token"] = token ?? string.Empty,
        ["AutodeskPulse:GitHub:SearchQueries:0"] = "revit api addin",
        ["AutodeskPulse:GitHub:SearchQueries:1"] = "civil 3d api",
        ["AutodeskPulse:GitHub:SearchQueries:2"] = "",
        ["AutodeskPulse:GitHub:SearchQueries:3"] = "",
    };

    private const string SearchResult = """
        {"total_count":4,"items":[
          {"full_name":"Nice3point/RevitTemplates","html_url":"https://github.com/Nice3point/RevitTemplates","description":"Templates for add-ins","fork":false,"archived":false,"topics":[]},
          {"full_name":"someone/RevitTemplates","html_url":"https://github.com/someone/RevitTemplates","description":"Revit add-in fork","fork":true,"archived":false},
          {"full_name":"old/RevitLegacyTools","html_url":"https://github.com/old/RevitLegacyTools","description":"Revit tools","fork":false,"archived":true},
          {"full_name":"misc/dotfiles","html_url":"https://github.com/misc/dotfiles","description":"My shell config","fork":false,"archived":false,"topics":["zsh"]},
          {"full_name":"bad name/../x","html_url":"https://github.com/x","description":"Revit","fork":false,"archived":false}
        ]}
        """;

    private const string CivilResult = """
        {"total_count":1,"items":[{"full_name":"acme/corridor-kit","description":"Helpers","fork":false,"archived":false,"topics":["civil-3d","autodesk"]}]}
        """;

    [Fact]
    public async Task Relevant_active_repositories_become_candidates_and_others_are_ignored()
    {
        var handler = new FakeFeedHandler()
            .Respond(Q1, _ => DiscoveryHost.Json(SearchResult))
            .Respond(Q2, _ => DiscoveryHost.Json(CivilResult));
        await using var factory = DiscoveryHost.Create(handler, Settings());

        var result = await factory.Services.GetRequiredService<GitHubDiscoveryService>().RunAsync(null, CancellationToken.None);

        Assert.Equal(2, result.CandidatesAdded);
        var sources = await factory.WithDbAsync(db => db.AutodeskFeedSources.AsNoTracking().OrderBy(s => s.FeedUrl).ToListAsync());
        Assert.Equal(
            ["https://github.com/Nice3point/RevitTemplates/releases.atom", "https://github.com/acme/corridor-kit/releases.atom"],
            sources.Select(s => s.FeedUrl));
        Assert.All(sources, s =>
        {
            Assert.Equal(SourceLifecycleState.Candidate, s.State);
            Assert.Equal(DiscoveryChannel.GitHubSearch, s.DiscoveredVia);
            Assert.Equal(AutodeskOriginChannel.GitHubReleasesAtom, s.OriginChannel);
            Assert.Equal(FeedSourceKinds.RssAtom, s.Kind);
        });
        Assert.Equal("Revit", sources.Single(s => s.FeedUrl.Contains("Nice3point")).DefaultProductsCsv);
        Assert.Equal("https://github.com/acme/corridor-kit", sources.Single(s => s.FeedUrl.Contains("acme")).SiteRootUrl);

        // Running again finds nothing new.
        var again = await factory.Services.GetRequiredService<GitHubDiscoveryService>().RunAsync(null, CancellationToken.None);
        Assert.Equal(0, again.CandidatesAdded);
    }

    [Fact]
    public async Task Unauthenticated_searches_are_spaced_at_least_seven_seconds_apart_and_send_no_token()
    {
        var throttle = new RecordingThrottle();
        var handler = new FakeFeedHandler()
            .Respond(Q1, _ => DiscoveryHost.Json("""{"items":[]}"""))
            .Respond(Q2, _ => DiscoveryHost.Json("""{"items":[]}"""));
        await using var factory = DiscoveryHost.Create(handler, Settings(), throttle);

        await factory.Services.GetRequiredService<GitHubDiscoveryService>().RunAsync(null, CancellationToken.None);

        Assert.Equal([TimeSpan.FromSeconds(7)], throttle.Delays);
        Assert.All(handler.Requests, r =>
        {
            Assert.Null(r.Headers.Authorization);
            Assert.Contains("HubertechPulse", r.Headers.UserAgent.ToString());
            Assert.Equal("2022-11-28", r.Headers.GetValues("X-GitHub-Api-Version").Single());
        });
    }

    [Fact]
    public async Task A_configured_token_is_sent_as_a_bearer_token_with_a_shorter_spacing()
    {
        var throttle = new RecordingThrottle();
        var handler = new FakeFeedHandler()
            .Respond(Q1, _ => DiscoveryHost.Json("""{"items":[]}"""))
            .Respond(Q2, _ => DiscoveryHost.Json("""{"items":[]}"""));
        await using var factory = DiscoveryHost.Create(handler, Settings("ghp_test"), throttle);

        await factory.Services.GetRequiredService<GitHubDiscoveryService>().RunAsync(null, CancellationToken.None);

        Assert.Equal([TimeSpan.FromSeconds(2)], throttle.Delays);
        Assert.All(handler.Requests, r => Assert.Equal("Bearer ghp_test", r.Headers.Authorization!.ToString()));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Rate_limit_responses_stop_the_run_pause_search_and_resume_with_the_unanswered_query(HttpStatusCode status)
    {
        var limited = true;
        var handler = new FakeFeedHandler()
            .Respond(Q1, _ =>
            {
                if (!limited) return DiscoveryHost.Json("""{"items":[]}""");
                var response = DiscoveryHost.Json("""{"message":"API rate limit exceeded"}""", status);
                response.Headers.Add("X-RateLimit-Remaining", "0");
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
                return response;
            })
            .Respond(Q2, _ => DiscoveryHost.Json("""{"items":[]}"""));
        await using var factory = DiscoveryHost.Create(handler, Settings());
        var gitHub = factory.Services.GetRequiredService<GitHubDiscoveryService>();

        var result = await gitHub.RunAsync(null, CancellationToken.None);
        var paused = await gitHub.RunAsync(null, CancellationToken.None);

        Assert.True(result.RateLimited);
        Assert.Equal([Q1], handler.RequestedUrls);
        Assert.True(paused.RateLimited);
        Assert.Equal(0, paused.QueriesRun);
        var until = await factory.WithDbAsync(db => AutodeskSettings.GetTimeAsync(db, AutodeskSettings.GitHubBackoffUntil, CancellationToken.None));
        Assert.InRange(until!.Value - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(91));

        // After the pause, the unanswered query runs first.
        limited = false;
        await factory.WithDbAsync(db => db.AppSettings.Where(s => s.Key == AutodeskSettings.GitHubBackoffUntil).ExecuteDeleteAsync());
        var resumed = await gitHub.RunAsync(null, CancellationToken.None);
        Assert.Equal(2, resumed.QueriesRun);
        Assert.Equal([Q1, Q1, Q2], handler.RequestedUrls);
    }

    [Fact]
    public async Task An_exhausted_remaining_header_stops_after_the_current_page()
    {
        var handler = new FakeFeedHandler()
            .Respond(Q1, _ =>
            {
                var response = DiscoveryHost.Json(SearchResult);
                response.Headers.Add("X-RateLimit-Remaining", "0");
                response.Headers.Add("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddSeconds(45).ToUnixTimeSeconds().ToString());
                return response;
            })
            .Respond(Q2, _ => DiscoveryHost.Json(CivilResult));
        await using var factory = DiscoveryHost.Create(handler, Settings());

        var result = await factory.Services.GetRequiredService<GitHubDiscoveryService>().RunAsync(null, CancellationToken.None);

        Assert.True(result.RateLimited);
        Assert.Equal(1, result.CandidatesAdded);
        Assert.Equal([Q1], handler.RequestedUrls);
    }

    [Fact]
    public async Task Candidates_are_promoted_on_a_valid_feed_and_retired_when_empty_or_missing()
    {
        const string good = "https://github.com/acme/good/releases.atom";
        const string empty = "https://github.com/acme/empty/releases.atom";
        const string gone = "https://github.com/acme/gone/releases.atom";
        var handler = new FakeFeedHandler()
            .RespondXml(good, DiscoveryHost.Atom(("v1.2.0", "v1.2.0", "Supports Revit 2027")))
            .RespondXml(empty, DiscoveryHost.Atom());
        await using var factory = DiscoveryHost.Create(handler);
        Task<Guid> Add(string url) => factory.AddAsync(s =>
        {
            s.FeedUrl = url;
            s.State = SourceLifecycleState.Candidate;
            s.DiscoveredVia = DiscoveryChannel.GitHubSearch;
            s.OriginChannel = AutodeskOriginChannel.GitHubReleasesAtom;
        });
        var goodId = await Add(good);
        var emptyId = await Add(empty);
        var goneId = await Add(gone);
        var sync = factory.Sync();

        var promoted = await sync.SyncSourceAsync(goodId, CancellationToken.None);
        var noEntries = await sync.SyncSourceAsync(emptyId, CancellationToken.None);
        var missing = await sync.SyncSourceAsync(goneId, CancellationToken.None);

        Assert.Equal(("Active", 1), (promoted!.State, promoted.Inserted));
        Assert.Equal("Retired", noEntries!.State);
        Assert.Equal("Retired", missing!.State);
        Assert.Equal(404, (await factory.SourceAsync(goneId)).LastHttpStatus);
        Assert.Equal(1, await factory.WithDbAsync(db => db.AutodeskItems.CountAsync()));

        var channel = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/autodesk/items?channel=github");
        Assert.Equal(1, channel.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Deleted_sources_are_never_rediscovered()
    {
        var handler = new FakeFeedHandler()
            .Respond(Q1, _ => DiscoveryHost.Json(SearchResult))
            .Respond(Q2, _ => DiscoveryHost.Json("""{"items":[]}"""));
        await using var factory = DiscoveryHost.Create(handler, Settings());
        var gitHub = factory.Services.GetRequiredService<GitHubDiscoveryService>();
        await gitHub.RunAsync(null, CancellationToken.None);
        var id = await factory.WithDbAsync(db => db.AutodeskFeedSources.Select(s => s.Id).SingleAsync());

        Assert.Equal(HttpStatusCode.NoContent, (await factory.CreateClient().DeleteAsync($"/api/autodesk/sources/{id}")).StatusCode);
        var again = await gitHub.RunAsync(null, CancellationToken.None);

        Assert.Equal(0, again.CandidatesAdded);
        Assert.Equal(0, await factory.WithDbAsync(db => db.AutodeskFeedSources.CountAsync()));
    }
}

/// <summary>Blogroll discovery: links from articles, feed autodiscovery and the keyword gate.</summary>
public class BlogrollDiscoveryTests
{
    private const string BlogFeed = "https://blog.example.com/feed.xml";

    [Fact]
    public async Task Linked_sites_become_active_only_when_enough_items_mention_autodesk_keywords()
    {
        var handler = new FakeFeedHandler()
            .RespondXml(BlogFeed, DiscoveryHost.Rss(("a1", "Revit 2027 API notes", "DirectShape")))
            .Respond("https://blog.example.com/a1", _ => DiscoveryHost.Html("""
                <html><body><article>
                  <a href="https://ontopic.example.net/posts/1">A great Revit blog</a>
                  <a href="https://offtopic.example.org/recipes">Lunch</a>
                  <a href="https://twitter.com/someone">Twitter</a>
                  <a href="/about">About</a>
                  <a href="mailto:me@example.com">Mail</a>
                </article></body></html>
                """))
            .Respond("https://ontopic.example.net/", _ => DiscoveryHost.Html(
                """<html><head><link rel="alternate" type="application/rss+xml" href="/feed.xml"></head></html>"""))
            .RespondXml("https://ontopic.example.net/feed.xml", DiscoveryHost.Rss(
                ("o1", "Revit API: IUpdater tips", "Dynamic model updates"),
                ("o2", "Civil 3D corridors from code", "Corridor API"),
                ("o3", "My holiday", "Pictures")))
            .Respond("https://offtopic.example.org/", _ => DiscoveryHost.Html(
                """<html><head><link rel="alternate" type="application/atom+xml" href="https://offtopic.example.org/atom"></head></html>"""))
            .RespondXml("https://offtopic.example.org/atom", DiscoveryHost.Rss(
                ("f1", "Sourdough basics", "Bread"),
                ("f2", "Mentions Revit once", "Only one keyword match"),
                ("f3", "Pasta", "Dinner")));
        await using var factory = DiscoveryHost.Create(handler, new()
        {
            ["AutodeskPulse:BlogrollDiscovery:Enabled"] = "true",
            ["AutodeskPulse:BlogrollDiscovery:MinKeywordMatches"] = "2",
        });
        var blog = await factory.AddAsync(s => { s.Name = "Blog"; s.FeedUrl = BlogFeed; });
        await factory.Sync().SyncSourceAsync(blog, CancellationToken.None);

        var result = await factory.Sync().RunDiscoveryAsync(CancellationToken.None);

        Assert.Equal(2, result!.BlogCandidates);
        Assert.Equal(1, result.CandidatesPromoted);
        Assert.Equal(1, result.CandidatesRejected);
        var sources = await factory.WithDbAsync(db => db.AutodeskFeedSources.AsNoTracking().ToListAsync());
        var on = sources.Single(s => s.FeedUrl == "https://ontopic.example.net/feed.xml");
        var off = sources.Single(s => s.FeedUrl == "https://offtopic.example.org/atom");
        Assert.Equal((SourceLifecycleState.Active, DiscoveryChannel.Blogroll), (on.State, on.DiscoveredVia));
        Assert.Equal("https://ontopic.example.net/", on.SiteRootUrl);
        Assert.Equal(SourceLifecycleState.Quarantined, off.State);
        Assert.Contains("Off-topic: 1 of 3", off.LastError);
        Assert.Equal(3, await factory.WithDbAsync(db => db.AutodeskItems.CountAsync(i => i.FeedSourceId == on.Id)));
        Assert.Equal(0, await factory.WithDbAsync(db => db.AutodeskItems.CountAsync(i => i.FeedSourceId == off.Id)));
        Assert.DoesNotContain(handler.RequestedUrls, u => u.Contains("twitter.com"));
        Assert.Contains("https://blog.example.com/robots.txt", handler.RequestedUrls);

        // Already-scanned articles are not fetched again.
        var before = handler.Requests.Count(r => r.RequestUri!.AbsoluteUri == "https://blog.example.com/a1");
        await factory.Services.GetRequiredService<AutodeskBlogrollDiscoveryService>().RunAsync(null, CancellationToken.None);
        Assert.Equal(before, handler.Requests.Count(r => r.RequestUri!.AbsoluteUri == "https://blog.example.com/a1"));
    }

    [Fact]
    public async Task Articles_disallowed_by_robots_txt_are_not_fetched()
    {
        var handler = new FakeFeedHandler()
            .RespondXml(BlogFeed, DiscoveryHost.Rss(("a1", "Revit 2027 API notes", "DirectShape")))
            .Respond("https://blog.example.com/robots.txt", _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("User-agent: *\nDisallow: /", Encoding.UTF8, "text/plain"),
            });
        await using var factory = DiscoveryHost.Create(handler, new() { ["AutodeskPulse:BlogrollDiscovery:Enabled"] = "true" });
        var blog = await factory.AddAsync(s => s.FeedUrl = BlogFeed);
        await factory.Sync().SyncSourceAsync(blog, CancellationToken.None);

        var result = await factory.Services.GetRequiredService<AutodeskBlogrollDiscoveryService>().RunAsync(null, CancellationToken.None);

        Assert.Equal(0, result.ArticlesScanned);
        Assert.DoesNotContain("https://blog.example.com/a1", handler.RequestedUrls);
    }

    [Fact]
    public void Outbound_origins_exclude_the_page_host_social_hosts_and_duplicates()
    {
        var html = Encoding.UTF8.GetBytes("""
            <a href="https://a.example.net/x">1</a><a href="https://a.example.net/y">2</a>
            <a href="//b.example.org/p">3</a><a href="/local">4</a><a href="https://www.linkedin.com/in/x">5</a>
            <a href="ftp://c.example.com/">6</a>
            """);

        var origins = AutodeskBlogrollDiscoveryService.ExtractExternalOrigins(html, new Uri("https://blog.example.com/post"));

        Assert.Equal(["https://a.example.net/", "https://b.example.org/"], origins.Select(o => o.AbsoluteUri));
    }
}

/// <summary>Healing, lifecycle overrides, pins and the built-in seed.</summary>
public class AutodeskLifecycleTests
{
    private const string Site = "https://feeds.example.com";

    private static HttpResponseMessage Moved(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location);
        return response;
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task A_permanent_redirect_onto_a_tracked_feed_retires_the_duplicate_and_keeps_its_items(HttpStatusCode status)
    {
        const string old = Site + "/old.xml";
        const string taken = Site + "/taken.xml";
        var handler = new FakeFeedHandler()
            .Respond(old, _ => Moved(status, taken))
            .RespondXml(taken, DiscoveryHost.Rss(("n1", "Revit API", "x")));
        await using var factory = DiscoveryHost.Create(handler);
        var duplicate = await factory.AddAsync(s => { s.Name = "Old"; s.FeedUrl = old; });
        var keeper = await factory.AddAsync(s => { s.Name = "Keeper"; s.FeedUrl = taken; });
        await factory.WithDbAsync(async db =>
        {
            db.AutodeskItems.Add(new AutodeskPulseItem
            {
                Id = Guid.CreateVersion7(), FeedSourceId = duplicate, ExternalId = "kept", Title = "Earlier item",
                Url = "https://feeds.example.com/kept", FetchedUtc = DateTimeOffset.UtcNow, SummaryText = "", ContentHash = "h",
            });
            return await db.SaveChangesAsync();
        });

        var result = await factory.Sync().SyncSourceAsync(duplicate, CancellationToken.None);

        Assert.Equal("Retired", result!.State);
        Assert.Null(result.HealedUrl);
        var retired = await factory.SourceAsync(duplicate);
        Assert.Equal(old, retired.FeedUrl);
        Assert.Contains("already tracked as \"Keeper\"", retired.LastError);
        Assert.Equal(SourceLifecycleState.Active, (await factory.SourceAsync(keeper)).State);
        Assert.Equal(1, await factory.WithDbAsync(db => db.AutodeskItems.CountAsync(i => i.FeedSourceId == duplicate)));

        // Retired sources are left out of background passes.
        Assert.DoesNotContain(await factory.Sync().SyncStaleAsync(CancellationToken.None), r => r.SourceId == duplicate);
    }

    [Fact]
    public async Task A_404_feed_is_recovered_from_its_stored_site_root()
    {
        const string broken = "https://cdn.example.com/feeds/revit.xml";
        const string fresh = "https://www.example.org/blog/rss";
        var handler = new FakeFeedHandler()
            .Respond("https://www.example.org/blog/", _ => DiscoveryHost.Html(
                $"""<html><head><link rel="alternate" type="application/rss+xml" href="{fresh}"></head></html>"""))
            .RespondXml(fresh, DiscoveryHost.Rss(("n1", "Revit API", "x")));
        await using var factory = DiscoveryHost.Create(handler);
        var id = await factory.AddAsync(s => { s.FeedUrl = broken; s.SiteRootUrl = "https://www.example.org/blog/"; });

        var result = await factory.Sync().SyncSourceAsync(id, CancellationToken.None);

        Assert.Equal(fresh, result!.HealedUrl);
        Assert.Equal(1, result.Inserted);
        var healed = await factory.SourceAsync(id);
        Assert.Equal(fresh, healed.FeedUrl);
        Assert.Equal(broken, healed.HealedFromUrl);
        Assert.NotNull(healed.HealedUtc);
        Assert.DoesNotContain("https://cdn.example.com/", handler.RequestedUrls);
    }

    [Fact]
    public async Task Pinned_sources_are_never_retired_or_quarantined_automatically()
    {
        const string old = Site + "/old.xml";
        const string taken = Site + "/taken.xml";
        const string empty = "https://github.com/acme/empty/releases.atom";
        const string offTopic = "https://cooking.example.net/feed";
        var handler = new FakeFeedHandler()
            .Respond(old, _ => Moved(HttpStatusCode.MovedPermanently, taken))
            .RespondXml(taken, DiscoveryHost.Rss(("n1", "Revit API", "x")))
            .RespondXml(empty, DiscoveryHost.Atom())
            .RespondXml(offTopic, DiscoveryHost.Rss(("c1", "Soup", "Leeks"), ("c2", "Bread", "Flour")));
        await using var factory = DiscoveryHost.Create(handler);
        var pinnedDuplicate = await factory.AddAsync(s => { s.FeedUrl = old; s.UserPinned = true; });
        await factory.AddAsync(s => { s.FeedUrl = taken; s.Name = "Other"; });
        var pinnedEmpty = await factory.AddAsync(s =>
        {
            s.FeedUrl = empty; s.UserPinned = true; s.State = SourceLifecycleState.Candidate;
            s.DiscoveredVia = DiscoveryChannel.GitHubSearch; s.OriginChannel = AutodeskOriginChannel.GitHubReleasesAtom;
        });
        var pinnedOffTopic = await factory.AddAsync(s =>
        {
            s.FeedUrl = offTopic; s.UserPinned = true; s.State = SourceLifecycleState.Candidate; s.DiscoveredVia = DiscoveryChannel.Blogroll;
        });
        var sync = factory.Sync();

        await sync.SyncSourceAsync(pinnedDuplicate, CancellationToken.None);
        await sync.SyncSourceAsync(pinnedEmpty, CancellationToken.None);
        await sync.SyncSourceAsync(pinnedOffTopic, CancellationToken.None);

        var duplicate = await factory.SourceAsync(pinnedDuplicate);
        Assert.Equal(SourceLifecycleState.Active, duplicate.State);
        Assert.Equal(old, duplicate.FeedUrl);
        Assert.Equal(SourceLifecycleState.Active, (await factory.SourceAsync(pinnedEmpty)).State);
        var drifted = await factory.SourceAsync(pinnedOffTopic);
        Assert.Equal(SourceLifecycleState.Stale, drifted.State); // Flagged, but kept and still synced.
        Assert.Equal(2, await factory.WithDbAsync(db => db.AutodeskItems.CountAsync(i => i.FeedSourceId == pinnedOffTopic)));

        // Unpinned, an off-topic blogroll source is quarantined on its next low-quality sync.
        await factory.WithDbAsync(db => db.AutodeskFeedSources.Where(s => s.Id == pinnedOffTopic)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.UserPinned, false)));
        await sync.SyncSourceAsync(pinnedOffTopic, CancellationToken.None);
        Assert.Equal(SourceLifecycleState.Quarantined, (await factory.SourceAsync(pinnedOffTopic)).State);
    }

    [Fact]
    public async Task Curated_sources_are_not_quarantined_for_low_keyword_density()
    {
        const string feed = "https://news.example.com/feed";
        var handler = new FakeFeedHandler().RespondXml(feed, DiscoveryHost.Rss(("x1", "Company picnic", "Fun"), ("x2", "Office move", "Boxes")));
        await using var factory = DiscoveryHost.Create(handler);
        var id = await factory.AddAsync(s => { s.FeedUrl = feed; s.DiscoveredVia = DiscoveryChannel.Manual; });

        await factory.Sync().SyncSourceAsync(id, CancellationToken.None);

        var source = await factory.SourceAsync(id);
        Assert.Equal(SourceLifecycleState.Active, source.State);
        Assert.True(source.QualityScore < BackoffPolicy.LowQualityThreshold);
    }

    [Fact]
    public async Task Sources_can_be_filtered_by_state_and_reinstated_or_retired_by_hand()
    {
        await using var factory = DiscoveryHost.Create(new FakeFeedHandler());
        var quarantined = await factory.AddAsync(s =>
        {
            s.FeedUrl = "https://q.example.com/feed"; s.State = SourceLifecycleState.Quarantined;
            s.ConsecutiveFailures = 9; s.NextRetryUtc = DateTimeOffset.UtcNow.AddDays(3); s.LastError = "HTTP 500";
        });
        var active = await factory.AddAsync(s => s.FeedUrl = "https://a.example.com/feed");
        var client = factory.CreateClient();

        var listed = await client.GetFromJsonAsync<JsonElement>("/api/autodesk/sources?state=quarantined");
        Assert.Equal([quarantined.ToString()], listed.EnumerateArray().Select(s => s.GetProperty("id").GetString()));
        var first = listed.EnumerateArray().Single();
        Assert.Equal("RssAtom", first.GetProperty("originChannel").GetString());
        Assert.Equal("blogs", first.GetProperty("channel").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/autodesk/sources?state=Sleeping")).StatusCode);

        var reinstated = await client.PatchAsJsonAsync($"/api/autodesk/sources/{quarantined}", new { state = "Active" });
        var body = await reinstated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Active", body.GetProperty("state").GetString());
        Assert.Equal(0, body.GetProperty("consecutiveFailures").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("nextRetryUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("lastError").ValueKind);

        var retired = await client.PatchAsJsonAsync($"/api/autodesk/sources/{active}", new { state = "retired", userPinned = true });
        var retiredBody = await retired.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Retired", retiredBody.GetProperty("state").GetString());
        Assert.True(retiredBody.GetProperty("userPinned").GetBoolean());

        var invalid = await client.PatchAsJsonAsync($"/api/autodesk/sources/{active}", new { state = "Quarantined" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("\"state\"", await invalid.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Built_in_sources_are_seeded_once_and_respect_pins_and_deletions()
    {
        using var temp = new TempPulseDirectory();
        Dictionary<string, string?> Seeded() => new() { ["AutodeskPulse:SeedBuiltInSources"] = "true" };

        Guid pinned, deleted;
        await using (var first = DiscoveryHost.Create(new FakeFeedHandler(), Seeded(), connectionString: temp.ConnectionString))
        {
            var sources = await first.WithDbAsync(db => db.AutodeskFeedSources.AsNoTracking().ToListAsync());
            Assert.Equal(AutodeskStarterSources.All.Select(s => new Uri(s.FeedUrl).AbsoluteUri).Order(), sources.Select(s => s.FeedUrl).Order());
            Assert.All(sources, s => Assert.Equal(DiscoveryChannel.Seed, s.DiscoveredVia));
            Assert.Equal(4, sources.Count(s => s.OriginChannel == AutodeskOriginChannel.GitHubReleasesAtom));
            Assert.Equal("Revit,Civil 3D,General", sources.Single(s => s.Name == "Dynamo Releases").DefaultProductsCsv);
            Assert.Equal("https://github.com/DynamoDS/Dynamo", sources.Single(s => s.Name == "Dynamo Releases").SiteRootUrl);

            pinned = sources.Single(s => s.Name == "Revit Official Blog").Id;
            deleted = sources.Single(s => s.Name == "AutoCAD Blog").Id;
            var client = first.CreateClient();
            (await client.PatchAsJsonAsync($"/api/autodesk/sources/{pinned}", new { userPinned = true })).EnsureSuccessStatusCode();
            (await client.DeleteAsync($"/api/autodesk/sources/{deleted}")).EnsureSuccessStatusCode();
        }

        await using var second = DiscoveryHost.Create(new FakeFeedHandler(), Seeded(), connectionString: temp.ConnectionString);
        var after = await second.WithDbAsync(db => db.AutodeskFeedSources.AsNoTracking().ToListAsync());
        Assert.Equal(AutodeskStarterSources.All.Count - 1, after.Count);
        Assert.DoesNotContain(after, s => s.Id == deleted);
        Assert.True(after.Single(s => s.Id == pinned).UserPinned);
    }

    [Fact]
    public async Task Manual_discovery_starts_in_the_background_and_reports_through_activity()
    {
        var handler = new FakeFeedHandler();
        await using var factory = DiscoveryHost.Create(handler);
        var client = factory.CreateClient();

        var response = await client.PostAsync("/api/autodesk/discover", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("/api/system/activity", response.Headers.Location!.OriginalString);

        JsonElement status = default;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            status = await client.GetFromJsonAsync<JsonElement>("/api/autodesk/discovery");
            if (!status.GetProperty("isDiscovering").GetBoolean() && status.GetProperty("lastDiscoveryUtc").ValueKind != JsonValueKind.Null) break;
            await Task.Delay(25);
        }

        Assert.False(status.GetProperty("isDiscovering").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, status.GetProperty("lastDiscoveryUtc").ValueKind);
        Assert.Empty(handler.Requests); // Every provider is off in tests unless enabled.
        var activity = await client.GetFromJsonAsync<JsonElement>("/api/system/activity");
        var autodesk = activity.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("moduleKey").GetString() == "autodesk");
        Assert.StartsWith("Discovery:", autodesk.GetProperty("lastMessage").GetString());
    }
}

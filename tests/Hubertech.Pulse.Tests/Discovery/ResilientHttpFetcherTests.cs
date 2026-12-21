using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Hubertech.Pulse.Api.Infrastructure.Discovery;

namespace Hubertech.Pulse.Tests.Discovery;

public class ResilientHttpFetcherTests
{
    private const string Origin = "https://feeds.example.com";

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task Permanent_redirects_report_the_new_url_for_rewriting(HttpStatusCode status)
    {
        var handler = new StubHandler()
            .Redirect($"{Origin}/old.xml", status, $"{Origin}/new.xml")
            .Text($"{Origin}/new.xml", "<rss/>");

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(new FetchRequest($"{Origin}/old.xml"), CancellationToken.None);

        Assert.Equal(FetchOutcome.Success, result.Outcome);
        Assert.Equal($"{Origin}/new.xml", result.FinalUrl!.AbsoluteUri);
        Assert.Equal($"{Origin}/new.xml", result.PermanentRedirectUrl!.AbsoluteUri);
        Assert.Equal("<rss/>", Encoding.UTF8.GetString(result.Body!));
        Assert.Equal([$"{Origin}/old.xml", $"{Origin}/new.xml"], handler.RequestedUrls);
    }

    [Fact]
    public async Task A_chain_of_permanent_redirects_reports_its_final_target()
    {
        var handler = new StubHandler()
            .Redirect($"{Origin}/a", HttpStatusCode.MovedPermanently, "https://moved.example.org/b")
            .Redirect("https://moved.example.org/b", HttpStatusCode.PermanentRedirect, "/c")
            .Text("https://moved.example.org/c", "ok");

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(new FetchRequest($"{Origin}/a"), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("https://moved.example.org/c", result.PermanentRedirectUrl!.AbsoluteUri);
    }

    [Fact]
    public async Task Temporary_redirects_are_followed_but_never_rewrite_the_stored_url()
    {
        var handler = new StubHandler()
            .Redirect($"{Origin}/feed", HttpStatusCode.Found, $"{Origin}/feed?session=1")
            .Text($"{Origin}/feed?session=1", "ok");

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(new FetchRequest($"{Origin}/feed"), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Null(result.PermanentRedirectUrl);
        Assert.Equal($"{Origin}/feed?session=1", result.FinalUrl!.AbsoluteUri);
    }

    [Fact]
    public async Task A_permanent_move_followed_by_a_temporary_hop_rewrites_to_the_permanent_target_only()
    {
        var handler = new StubHandler()
            .Redirect($"{Origin}/old", HttpStatusCode.MovedPermanently, $"{Origin}/new")
            .Redirect($"{Origin}/new", HttpStatusCode.TemporaryRedirect, $"{Origin}/new?cdn=7")
            .Text($"{Origin}/new?cdn=7", "ok");

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(new FetchRequest($"{Origin}/old"), CancellationToken.None);

        Assert.Equal($"{Origin}/new", result.PermanentRedirectUrl!.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://127.0.0.1/admin")]
    [InlineData("http://localhost:5180/api/system/backup")]
    [InlineData("http://10.1.2.3/")]
    [InlineData("http://172.16.0.9/")]
    [InlineData("http://192.168.0.1/router")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://router.home.test/")]
    [InlineData("https://db.internal.test/")]
    [InlineData("http://loopback.test/")]
    [InlineData("file:///c:/windows/win.ini")]
    public async Task Redirects_to_loopback_or_private_addresses_are_blocked_before_any_request(string target)
    {
        var lookups = new List<string>();
        var handler = new StubHandler().Redirect($"{Origin}/feed", HttpStatusCode.MovedPermanently, target);

        var result = await DiscoveryKit.Fetcher(handler, DiscoveryKit.Validator(lookups))
            .FetchAsync(new FetchRequest($"{Origin}/feed"), CancellationToken.None);

        Assert.Equal(FetchOutcome.Blocked, result.Outcome);
        Assert.Contains("blocked", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Null(result.PermanentRedirectUrl);
        Assert.Equal([$"{Origin}/feed"], handler.RequestedUrls); // The unsafe target was never requested.
    }

    [Fact]
    public async Task Unsafe_start_urls_are_rejected_without_a_request()
    {
        var handler = new StubHandler();

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(new FetchRequest("http://127.0.0.1:5180/health"), CancellationToken.None);

        Assert.Equal(FetchOutcome.Blocked, result.Outcome);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task More_than_five_redirects_stop_the_fetch()
    {
        var handler = new StubHandler();
        for (var i = 0; i < 7; i++)
        {
            handler.Redirect($"{Origin}/r{i}", HttpStatusCode.Found, $"{Origin}/r{i + 1}");
        }

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(new FetchRequest($"{Origin}/r0"), CancellationToken.None);

        Assert.Equal(FetchOutcome.TooManyRedirects, result.Outcome);
        Assert.Equal(ResilientHttpFetcher.MaxRedirects + 1, handler.Requests.Count);
    }

    [Fact]
    public async Task Conditional_requests_return_not_modified_on_304()
    {
        var lastModified = new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero);
        var handler = new StubHandler().On($"{Origin}/feed.xml", _ => new HttpResponseMessage(HttpStatusCode.NotModified));

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(new FetchRequest($"{Origin}/feed.xml")
        {
            ETag = "\"v7\"",
            IfModifiedSince = lastModified,
        }, CancellationToken.None);

        Assert.Equal(FetchOutcome.NotModified, result.Outcome);
        Assert.True(result.NotModified);
        Assert.Null(result.Body);
        Assert.Equal("\"v7\"", result.ETag);
        var sent = Assert.Single(handler.Requests);
        Assert.Equal("\"v7\"", Assert.Single(sent.Headers.IfNoneMatch).ToString());
        Assert.Equal(lastModified, sent.Headers.IfModifiedSince);
        Assert.Contains("HubertechPulse", sent.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task Successful_responses_return_validators_for_the_next_conditional_request()
    {
        var lastModified = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        var handler = new StubHandler().On($"{Origin}/feed.xml", _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<rss/>", Encoding.UTF8, "application/rss+xml") };
            response.Headers.ETag = new EntityTagHeaderValue("\"v8\"");
            response.Content.Headers.LastModified = lastModified;
            return response;
        });

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(new FetchRequest($"{Origin}/feed.xml"), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("\"v8\"", result.ETag);
        Assert.Equal(lastModified, result.LastModified);
        Assert.Equal("application/rss+xml", result.ContentType);
        Assert.Equal(200, result.StatusCode);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    public async Task Compressed_responses_are_decompressed(string encoding)
    {
        const string xml = "<rss version=\"2.0\"><channel><title>Compressed</title></channel></rss>";
        var handler = new StubHandler().On($"{Origin}/feed.xml", _ =>
        {
            var content = new ByteArrayContent(encoding == "gzip" ? DiscoveryKit.Gzip(xml) : DiscoveryKit.Deflate(xml));
            content.Headers.ContentEncoding.Add(encoding);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(new FetchRequest($"{Origin}/feed.xml"), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(xml, Encoding.UTF8.GetString(result.Body!));
    }

    [Fact]
    public async Task The_size_cap_applies_to_the_decompressed_body()
    {
        var bomb = DiscoveryKit.Gzip(new string('a', 64 * 1024)); // ~100 bytes on the wire, 64 KB decompressed.
        var handler = new StubHandler().On($"{Origin}/feed.xml", _ =>
        {
            var content = new ByteArrayContent(bomb);
            content.Headers.ContentEncoding.Add("gzip");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(
            new FetchRequest($"{Origin}/feed.xml") { MaxResponseBytes = 16 * 1024 }, CancellationToken.None);

        Assert.Equal(FetchOutcome.TooLarge, result.Outcome);
        Assert.Contains("16 KB", result.Error);
    }

    [Fact]
    public async Task Declared_lengths_over_the_cap_are_rejected_before_reading()
    {
        var handler = new StubHandler().Text($"{Origin}/big", new string('x', 2048));

        var result = await DiscoveryKit.Fetcher(handler, options: new AutoDiscoveryOptions { MaxResponseBytes = 1024 })
            .FetchAsync(new FetchRequest($"{Origin}/big"), CancellationToken.None);

        Assert.Equal(FetchOutcome.TooLarge, result.Outcome);
    }

    [Fact]
    public async Task Http_errors_carry_the_status_code()
    {
        var handler = new StubHandler().On($"{Origin}/gone", _ => new HttpResponseMessage(HttpStatusCode.Gone));

        var result = await DiscoveryKit.Fetcher(handler).FetchAsync(new FetchRequest($"{Origin}/gone"), CancellationToken.None);

        Assert.Equal(FetchOutcome.HttpError, result.Outcome);
        Assert.Equal(410, result.StatusCode);
        Assert.Contains("410", result.Error);
    }

    [Fact]
    public async Task Slow_responses_time_out_with_a_clear_error()
    {
        var slow = new SlowHandler(TimeSpan.FromSeconds(10));

        var result = await DiscoveryKit.Fetcher(slow).FetchAsync(
            new FetchRequest($"{Origin}/slow") { Timeout = TimeSpan.FromMilliseconds(100) }, CancellationToken.None);

        Assert.Equal(FetchOutcome.Timeout, result.Outcome);
        Assert.Contains("Timed out", result.Error);
    }

    [Fact]
    public void The_primary_handler_disables_auto_redirects_and_decompresses_gzip_and_deflate()
    {
        using var handler = ResilientHttpFetcher.CreatePrimaryHandler(DiscoveryKit.Validator());

        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(DecompressionMethods.GZip | DecompressionMethods.Deflate, handler.AutomaticDecompression);
        Assert.False(handler.UseProxy);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public async Task The_named_client_from_the_request_is_used()
    {
        var factory = new StubHttpClientFactory(new StubHandler().Text($"{Origin}/x", "ok"));
        var fetcher = new ResilientHttpFetcher(factory, DiscoveryKit.Validator(),
            Microsoft.Extensions.Options.Options.Create(new AutoDiscoveryOptions()));

        await fetcher.FetchAsync(new FetchRequest($"{Origin}/x") { ClientName = "autodesk-feeds" }, CancellationToken.None);

        Assert.Equal(["autodesk-feeds"], factory.RequestedNames);
    }

    private sealed class SlowHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}

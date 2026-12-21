using System.Net;
using System.Text;
using Hubertech.Pulse.Api.Modules.Autodesk;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Hubertech.Pulse.Tests.Autodesk;

/// <summary>Scripted stand-in for the network. Responses are keyed by absolute URL; requests are recorded.</summary>
public sealed class FakeFeedHandler : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes = new();

    public List<HttpRequestMessage> Requests { get; } = [];

    public FakeFeedHandler Respond(string url, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _routes[new Uri(url).AbsoluteUri] = respond;
        return this;
    }

    public FakeFeedHandler RespondXml(string url, string xml, string? etag = null) => Respond(url, _ =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "application/rss+xml") };
        if (etag is not null) response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
        return response;
    });

    public IEnumerable<string> RequestedUrls => Requests.Select(r => r.RequestUri!.AbsoluteUri);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(_routes.TryGetValue(request.RequestUri!.AbsoluteUri, out var respond)
            ? respond(request)
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

public static class AutodeskTestHost
{
    public static PulseApiFactory Create(FakeFeedHandler handler, Action<IServiceCollection>? configure = null) => new()
    {
        ConfigureServices = services =>
        {
            services.AddHttpClient(AutodeskFeedSyncService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
            configure?.Invoke(services);
        },
    };

    public static async Task<Guid> AddSourceAsync(
        this PulseApiFactory factory, string url, string kind = FeedSourceKinds.RssAtom, string defaultProducts = "",
        string defaultTags = "", bool enabled = true, DateTimeOffset? lastSynced = null, string name = "Test feed")
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulseDbContext>();
        var source = new AutodeskFeedSource
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            FeedUrl = new Uri(url).AbsoluteUri,
            Kind = kind,
            DefaultProductsCsv = defaultProducts,
            DefaultTagsCsv = defaultTags,
            IsEnabled = enabled,
            LastSyncedUtc = lastSynced,
        };
        db.AutodeskFeedSources.Add(source);
        await db.SaveChangesAsync();
        return source.Id;
    }

    public static AutodeskFeedSyncService Sync(this PulseApiFactory factory) =>
        factory.Services.GetRequiredService<AutodeskFeedSyncService>();

    public static async Task<T> WithDbAsync<T>(this PulseApiFactory factory, Func<PulseDbContext, Task<T>> action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<PulseDbContext>());
    }

    /// <summary>Builds an RSS 2.0 document; each item is (guid, title, description, pubDate).</summary>
    public static string Rss(params (string Guid, string Title, string Description, string? PubDate)[] items)
    {
        var sb = new StringBuilder("""<?xml version="1.0" encoding="utf-8"?><rss version="2.0" xmlns:dc="http://purl.org/dc/elements/1.1/"><channel><title>Feed</title>""");
        foreach (var (guid, title, description, pubDate) in items)
        {
            sb.Append("<item>")
              .Append("<title>").Append(System.Security.SecurityElement.Escape(title)).Append("</title>")
              .Append("<link>https://blog.example.com/").Append(Uri.EscapeDataString(guid)).Append("</link>")
              .Append("<guid isPermaLink=\"false\">").Append(System.Security.SecurityElement.Escape(guid)).Append("</guid>")
              .Append("<dc:creator>Author ").Append(System.Security.SecurityElement.Escape(guid)).Append("</dc:creator>")
              .Append("<description>").Append(System.Security.SecurityElement.Escape(description)).Append("</description>");
            if (pubDate is not null) sb.Append("<pubDate>").Append(pubDate).Append("</pubDate>");
            sb.Append("</item>");
        }
        return sb.Append("</channel></rss>").ToString();
    }
}

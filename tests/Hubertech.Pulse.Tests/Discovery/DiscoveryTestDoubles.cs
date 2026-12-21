using System.IO.Compression;
using System.Net;
using System.Text;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Tests.Discovery;

/// <summary>Scripted network: responses keyed by absolute URL (404 otherwise); every request is recorded.</summary>
public sealed class StubHandler : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes = new();

    public List<HttpRequestMessage> Requests { get; } = [];

    public IReadOnlyList<string> RequestedUrls => Requests.Select(r => r.RequestUri!.AbsoluteUri).ToList();

    public StubHandler On(string url, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _routes[new Uri(url).AbsoluteUri] = respond;
        return this;
    }

    public StubHandler Text(string url, string body, string mediaType = "text/plain") =>
        On(url, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) });

    public StubHandler Redirect(string url, HttpStatusCode status, string location) => On(url, _ =>
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    });

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(_routes.TryGetValue(request.RequestUri!.AbsoluteUri, out var respond)
            ? respond(request)
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

public sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public List<string> RequestedNames { get; } = [];

    public HttpClient CreateClient(string name)
    {
        RequestedNames.Add(name);
        return new HttpClient(handler, disposeHandler: false);
    }
}

public static class DiscoveryKit
{
    /// <summary>Fake DNS: *.internal.test → 10.0.0.7, *.home.test → 192.168.1.20, loopback.test → 127.0.0.1, else public.</summary>
    public static SafeUrlValidator Validator(List<string>? lookups = null) => new((host, _) =>
    {
        lookups?.Add(host);
        var address = host switch
        {
            _ when host.EndsWith("internal.test", StringComparison.OrdinalIgnoreCase) => "10.0.0.7",
            _ when host.EndsWith("home.test", StringComparison.OrdinalIgnoreCase) => "192.168.1.20",
            "loopback.test" => "127.0.0.1",
            _ => "93.184.216.34",
        };
        return Task.FromResult(new[] { IPAddress.Parse(address) });
    });

    public static ResilientHttpFetcher Fetcher(HttpMessageHandler handler, SafeUrlValidator? validator = null, AutoDiscoveryOptions? options = null) =>
        new(new StubHttpClientFactory(handler), validator ?? Validator(), Options.Create(options ?? new AutoDiscoveryOptions()));

    public static byte[] Gzip(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(text));
        }
        return output.ToArray();
    }

    public static byte[] Deflate(string text)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(Encoding.UTF8.GetBytes(text));
        }
        return output.ToArray();
    }
}

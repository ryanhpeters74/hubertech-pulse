using System.Diagnostics;
using System.Net;
using Hubertech.Pulse.Api.Infrastructure.Discovery;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Rf;

public readonly record struct ProbeOutcome(bool IsOnline, int? LatencyMs, int? StatusCode, string? Error);

/// <summary>
/// Reachability check for a receiver's web page: <c>HEAD</c>, then (if that is refused) <c>GET</c> with
/// <see cref="HttpCompletionOption.ResponseHeadersRead"/>, disposed as soon as the headers arrive, so no page, audio
/// or waterfall data is downloaded. 2xx and 3xx count as online. Redirects are not followed.
/// The client's handler is <c>SafeUrlValidator.CreateHandler</c>: every connection is checked against the address
/// actually dialled, so a registry entry can never point the prober at loopback, private or link-local hosts.
/// </summary>
public class ReceiverProber(IHttpClientFactory httpClientFactory, IOptions<AutoDiscoveryOptions> options)
{
    public const string HttpClientName = "rf-probe";

    public virtual async Task<ProbeOutcome> ProbeAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return new ProbeOutcome(false, null, null, "Invalid URL");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var client = httpClientFactory.CreateClient(HttpClientName);
        try
        {
            var head = await SendAsync(client, HttpMethod.Head, uri, deadline.Token);
            if (head.IsOnline)
            {
                return head;
            }
            // Some receiver web servers reject HEAD (405/501, or 404 from a minimal router): ask for headers via GET.
            var get = await SendAsync(client, HttpMethod.Get, uri, deadline.Token);
            return get;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProbeOutcome(false, null, null, "Timed out");
        }
        catch (HttpRequestException ex)
        {
            return new ProbeOutcome(false, null, null, ex.InnerException?.Message ?? ex.Message);
        }
    }

    private async Task<ProbeOutcome> SendAsync(HttpClient client, HttpMethod method, Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.UserAgent.ParseAdd(options.Value.UserAgent);
        request.Headers.Accept.ParseAdd("text/html, */*;q=0.5");
        var stopwatch = Stopwatch.StartNew();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        stopwatch.Stop();
        var status = (int)response.StatusCode;
        var online = status is >= 200 and < 400;
        return new ProbeOutcome(online, online ? (int)Math.Min(stopwatch.ElapsedMilliseconds, int.MaxValue) : null, status,
            online ? null : $"HTTP {status}");
    }

    /// <summary>Primary handler for <see cref="HttpClientName"/>: SSRF-checked connects, no redirects, no proxy.</summary>
    public static SocketsHttpHandler CreatePrimaryHandler(Infrastructure.Security.SafeUrlValidator validator, TimeSpan connectTimeout)
    {
        var handler = validator.CreateHandler(maxRedirects: 0, connectTimeout: connectTimeout);
        handler.AllowAutoRedirect = false;
        handler.AutomaticDecompression = DecompressionMethods.None;
        handler.MaxConnectionsPerServer = 2;
        return handler;
    }
}

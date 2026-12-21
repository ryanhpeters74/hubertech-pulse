using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Hubertech.Pulse.Api.Infrastructure.Security;

namespace Hubertech.Pulse.Api.Modules.Recipes;

public sealed class CrawlFetchException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record FetchedResource(Uri FinalUri, HttpStatusCode StatusCode, string? MediaType, string? CharSet, byte[] Body)
{
    public bool IsSuccess => (int)StatusCode is >= 200 and < 300;

    public string DecodeText()
    {
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(CharSet))
        {
            try
            {
                encoding = Encoding.GetEncoding(CharSet.Trim('"', ' '));
            }
            catch (ArgumentException)
            {
                // Unknown charset label: UTF-8 is the web default.
            }
        }
        return encoding.GetString(Body);
    }
}

/// <summary>
/// Per-host politeness: one request at a time per host, and at least <see cref="MinimumSpacing"/> between the
/// end of one request and the start of the next. Waiting is cancellable.
/// </summary>
public sealed class HostRequestThrottle(TimeProvider timeProvider, TimeSpan minimumSpacing)
{
    public static readonly TimeSpan DefaultSpacing = TimeSpan.FromMilliseconds(2000);

    private readonly ConcurrentDictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan MinimumSpacing { get; } = minimumSpacing;

    public async Task<T> RunAsync<T>(string host, Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        var state = _hosts.GetOrAdd(host, _ => new HostState());
        await state.Gate.WaitAsync(ct);
        try
        {
            var wait = state.NextAllowedUtc - timeProvider.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, timeProvider, ct);
            }
            try
            {
                return await action(ct);
            }
            finally
            {
                state.NextAllowedUtc = timeProvider.GetUtcNow() + MinimumSpacing;
            }
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private sealed class HostState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset NextAllowedUtc { get; set; }
    }
}

/// <summary>
/// The crawler's only way out to the network. Every request: passes <see cref="SafeUrlValidator"/> syntax checks and
/// goes through its connect-time IP filter (named clients use <see cref="SafeUrlValidator.CreateHandler"/>, so
/// redirects and DNS rebinding are covered), waits its turn on the host throttle, holds one of
/// <see cref="MaxConcurrentRequests"/> global slots, has a hard timeout and a streamed size cap.
/// </summary>
public sealed class RecipeFetcher(IHttpClientFactory httpClientFactory, HostRequestThrottle throttle)
{
    public const string PageClientName = "recipes-pages";
    public const string RobotsClientName = "recipes-robots";
    public const int MaxConcurrentRequests = 4;
    public const string UserAgent = "HubertechPulse/1.0 (local recipe reader; honors robots.txt)";
    public const string RobotsProductToken = "HubertechPulse";

    private readonly SemaphoreSlim _global = new(MaxConcurrentRequests, MaxConcurrentRequests);

    public async Task<FetchedResource> FetchAsync(
        string clientName, Uri uri, long maxBytes, TimeSpan timeout, string accept, CancellationToken ct)
    {
        var syntax = SafeUrlValidator.ValidateSyntax(uri.AbsoluteUri);
        if (!syntax.IsAllowed)
        {
            throw new CrawlFetchException($"URL rejected: {syntax.Reason}");
        }

        return await throttle.RunAsync(uri.IdnHost, async token =>
        {
            await _global.WaitAsync(token);
            try
            {
                return await SendAsync(clientName, syntax.Uri!, maxBytes, timeout, accept, token);
            }
            finally
            {
                _global.Release();
            }
        }, ct);
    }

    private async Task<FetchedResource> SendAsync(
        string clientName, Uri uri, long maxBytes, TimeSpan timeout, string accept, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            var client = httpClientFactory.CreateClient(clientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.Accept.ParseAdd(accept);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            var finalUri = response.RequestMessage?.RequestUri ?? uri;
            var contentType = response.Content.Headers.ContentType;
            if (response.Content.Headers.ContentLength > maxBytes)
            {
                throw new CrawlFetchException($"Response from {finalUri.Host} exceeds the {FormatBytes(maxBytes)} limit.");
            }

            using var body = new MemoryStream();
            await using (var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buffer, timeoutCts.Token)) > 0)
                {
                    if (body.Length + read > maxBytes)
                    {
                        throw new CrawlFetchException($"Response from {finalUri.Host} exceeds the {FormatBytes(maxBytes)} limit.");
                    }
                    body.Write(buffer, 0, read);
                }
            }

            return new FetchedResource(finalUri, response.StatusCode, contentType?.MediaType, contentType?.CharSet, body.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CrawlFetchException($"{uri.Host} timed out after {timeout.TotalSeconds:0} seconds.");
        }
        catch (HttpRequestException ex)
        {
            throw new CrawlFetchException($"{uri.Host}: {ex.Message}", ex);
        }
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024)} MB" : $"{bytes / 1024} KB";
}

using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Infrastructure.Discovery;

public enum FetchOutcome
{
    Success,
    NotModified,
    HttpError,
    Blocked,
    TooLarge,
    TooManyRedirects,
    Timeout,
    NetworkError,
}

public sealed record FetchRequest(string Url)
{
    public string? ETag { get; init; }
    public DateTimeOffset? IfModifiedSince { get; init; }
    public string? Accept { get; init; }

    /// <summary>Overrides <see cref="AutoDiscoveryOptions.MaxResponseBytes"/> for this call.</summary>
    public long? MaxResponseBytes { get; init; }

    /// <summary>Overrides <see cref="AutoDiscoveryOptions.RequestTimeout"/> for this call.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Extra request headers (e.g. <c>Authorization</c>, <c>X-GitHub-Api-Version</c>). They are sent to the
    /// requested host only and dropped if a redirect leaves it, so credentials never follow a redirect elsewhere.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>Named client to use; it must be configured with <see cref="ResilientHttpFetcher.CreatePrimaryHandler"/>.</summary>
    public string ClientName { get; init; } = ResilientHttpFetcher.HttpClientName;
}

public sealed record FetchResult
{
    public required FetchOutcome Outcome { get; init; }
    public required Uri RequestedUrl { get; init; }

    /// <summary>The URL that produced the final response (after redirects).</summary>
    public Uri? FinalUrl { get; init; }

    /// <summary>
    /// Set when the request reached its target only through permanent redirects (301/308) from the start:
    /// callers should store this URL in place of the requested one.
    /// </summary>
    public Uri? PermanentRedirectUrl { get; init; }

    public int? StatusCode { get; init; }
    public string? ETag { get; init; }
    public DateTimeOffset? LastModified { get; init; }
    public string? ContentType { get; init; }
    public string? Charset { get; init; }
    public byte[]? Body { get; init; }
    public string? Error { get; init; }

    /// <summary>Response headers of the final response (case-insensitive; multiple values comma-joined).</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    /// <summary><c>Retry-After</c> as a delay (seconds or HTTP date), if the server sent one.</summary>
    public TimeSpan? RetryAfter { get; init; }

    public bool IsSuccess => Outcome == FetchOutcome.Success;
    public bool NotModified => Outcome == FetchOutcome.NotModified;
}

/// <summary>
/// Outbound GET with SSRF protection, manual redirect handling, conditional requests and hard limits.
/// <list type="bullet">
/// <item>Uses a named client whose primary handler is <see cref="SafeUrlValidator.CreateHandler"/> with automatic
/// redirects off, so every connection (including after a redirect) is checked against the IP actually dialled.</item>
/// <item>Follows at most <see cref="MaxRedirects"/> redirects itself; each <c>Location</c> is resolved and
/// re-validated through <see cref="SafeUrlValidator.ValidateAsync"/> before it is requested.</item>
/// <item>Reports <see cref="FetchResult.PermanentRedirectUrl"/> for 301/308 chains so stored URLs self-heal.</item>
/// <item>Sends <c>If-None-Match</c> / <c>If-Modified-Since</c> and returns <see cref="FetchOutcome.NotModified"/> on 304.</item>
/// <item>gzip / deflate bodies are decompressed (by the handler, or here when a handler left them encoded);
/// the size cap applies to the decompressed body.</item>
/// </list>
/// </summary>
public sealed class ResilientHttpFetcher(
    IHttpClientFactory httpClientFactory,
    SafeUrlValidator validator,
    IOptions<AutoDiscoveryOptions> options)
{
    public const string HttpClientName = "resilient-fetch";
    public const int MaxRedirects = 5;

    private readonly AutoDiscoveryOptions _options = options.Value;

    /// <summary>The primary handler every client used with this fetcher must have.</summary>
    public static SocketsHttpHandler CreatePrimaryHandler(SafeUrlValidator validator)
    {
        var handler = validator.CreateHandler(maxRedirects: 0);
        handler.AllowAutoRedirect = false;
        handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        return handler;
    }

    public async Task<FetchResult> FetchAsync(FetchRequest request, CancellationToken ct)
    {
        var syntax = SafeUrlValidator.ValidateSyntax(request.Url);
        var requested = syntax.Uri ?? (Uri.TryCreate(request.Url, UriKind.Absolute, out var parsed) ? parsed : new Uri("about:blank"));
        if (!syntax.IsAllowed || syntax.Uri is null)
        {
            return Fail(FetchOutcome.Blocked, requested, $"URL rejected: {syntax.Reason}");
        }

        var timeoutSpan = request.Timeout ?? _options.RequestTimeout;
        var maxBytes = request.MaxResponseBytes ?? _options.MaxResponseBytes;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutSpan);

        var client = httpClientFactory.CreateClient(request.ClientName);
        var current = syntax.Uri;
        Uri? permanent = null;
        var permanentChain = true;

        try
        {
            for (var hop = 0; ; hop++)
            {
                using var message = BuildRequest(current, request, sameHost: string.Equals(current.IdnHost, syntax.Uri.IdnHost, StringComparison.OrdinalIgnoreCase));
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var status = (int)response.StatusCode;

                if (IsRedirect(response.StatusCode))
                {
                    if (response.Headers.Location is not { } location)
                    {
                        return Fail(FetchOutcome.HttpError, requested, $"HTTP {status} redirect without a Location header.", current, status);
                    }
                    if (hop >= MaxRedirects)
                    {
                        return Fail(FetchOutcome.TooManyRedirects, requested, $"Stopped after {MaxRedirects} redirects.", current, status);
                    }

                    var target = location.IsAbsoluteUri ? location : new Uri(current, location);
                    var check = await validator.ValidateAsync(target.AbsoluteUri, timeout.Token);
                    if (!check.IsAllowed || check.Uri is null)
                    {
                        return Fail(FetchOutcome.Blocked, requested, $"Redirect to {target} blocked: {check.Reason}", current, status);
                    }

                    if (permanentChain && response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.PermanentRedirect)
                    {
                        permanent = check.Uri;
                    }
                    else
                    {
                        permanentChain = false;
                    }
                    current = check.Uri;
                    continue;
                }

                var headers = CollectHeaders(response);
                var retryAfter = response.Headers.RetryAfter is { } ra
                    ? ra.Delta ?? (ra.Date is { } date ? date - DateTimeOffset.UtcNow : null)
                    : null;
                var etag = response.Headers.ETag?.ToString();
                var lastModified = response.Content.Headers.LastModified;

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    return new FetchResult
                    {
                        Outcome = FetchOutcome.NotModified, RequestedUrl = requested, FinalUrl = current,
                        PermanentRedirectUrl = permanent, StatusCode = status, ETag = etag ?? request.ETag,
                        LastModified = lastModified ?? request.IfModifiedSince, Headers = headers, RetryAfter = retryAfter,
                    };
                }

                if (!response.IsSuccessStatusCode)
                {
                    // Error bodies are kept (capped) because APIs explain throttling there.
                    var errorBody = response.Content.Headers.ContentLength is null or <= 64 * 1024
                        ? await ReadBodyAsync(response.Content, 64 * 1024, timeout.Token)
                        : null;
                    return Fail(FetchOutcome.HttpError, requested, $"HTTP {status} {response.ReasonPhrase}".Trim(), current, status, permanent)
                        with { Headers = headers, RetryAfter = retryAfter, Body = errorBody };
                }

                if (response.Content.Headers.ContentLength > maxBytes)
                {
                    return Fail(FetchOutcome.TooLarge, requested, TooLargeMessage(maxBytes), current, status, permanent);
                }

                var body = await ReadBodyAsync(response.Content, maxBytes, timeout.Token);
                if (body is null)
                {
                    return Fail(FetchOutcome.TooLarge, requested, TooLargeMessage(maxBytes), current, status, permanent);
                }

                return new FetchResult
                {
                    Outcome = FetchOutcome.Success, RequestedUrl = requested, FinalUrl = current,
                    PermanentRedirectUrl = permanent, StatusCode = status, ETag = etag, LastModified = lastModified,
                    ContentType = response.Content.Headers.ContentType?.MediaType,
                    Charset = response.Content.Headers.ContentType?.CharSet, Body = body,
                    Headers = headers, RetryAfter = retryAfter,
                };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail(FetchOutcome.Timeout, requested, $"Timed out after {timeoutSpan.TotalSeconds:0} seconds.", current);
        }
        catch (HttpRequestException ex)
        {
            var blocked = ex.Message.StartsWith("Outbound request blocked", StringComparison.Ordinal);
            return Fail(blocked ? FetchOutcome.Blocked : FetchOutcome.NetworkError, requested, ex.Message, current);
        }
        catch (InvalidDataException ex)
        {
            return Fail(FetchOutcome.NetworkError, requested, $"Could not decompress the response: {ex.Message}", current);
        }
    }

    private static Dictionary<string, string> CollectHeaders(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
        {
            headers[name] = string.Join(", ", values);
        }
        return headers;
    }

    private HttpRequestMessage BuildRequest(Uri uri, FetchRequest request, bool sameHost)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, uri);
        message.Headers.UserAgent.ParseAdd(_options.UserAgent);
        if (sameHost && request.Headers is { } extra)
        {
            foreach (var (name, value) in extra)
            {
                message.Headers.TryAddWithoutValidation(name, value);
            }
        }
        message.Headers.Accept.ParseAdd(request.Accept ?? "*/*");
        if (request.ETag is not null && EntityTagHeaderValue.TryParse(request.ETag, out var etag))
        {
            message.Headers.IfNoneMatch.Add(etag);
        }
        if (request.IfModifiedSince is { } since)
        {
            message.Headers.IfModifiedSince = since;
        }
        return message;
    }

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    /// <summary>Reads at most <paramref name="maxBytes"/> (decompressed); null when the body is larger.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        await using var raw = await content.ReadAsStreamAsync(ct);

        // The handler normally decompresses and drops Content-Encoding; this covers handlers that did not.
        var encoding = content.Headers.ContentEncoding.LastOrDefault()?.ToLowerInvariant();
        await using Stream decoded = encoding switch
        {
            "gzip" or "x-gzip" => new GZipStream(raw, CompressionMode.Decompress),
            "deflate" => new ZLibStream(raw, CompressionMode.Decompress),
            _ => raw,
        };

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await decoded.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string TooLargeMessage(long maxBytes) => $"Response exceeds the {FormatBytes(maxBytes)} limit.";

    public static string FormatBytes(long bytes) => bytes >= 1024 * 1024 && bytes % (1024 * 1024) == 0
        ? $"{bytes / (1024 * 1024)} MB"
        : bytes >= 1024 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB") : $"{bytes} bytes";

    private static FetchResult Fail(
        FetchOutcome outcome, Uri requested, string error, Uri? final = null, int? status = null, Uri? permanent = null) => new()
    {
        Outcome = outcome, RequestedUrl = requested, FinalUrl = final, StatusCode = status,
        PermanentRedirectUrl = permanent, Error = error,
    };
}

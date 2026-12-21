using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Rf;

namespace Hubertech.Pulse.Api.Modules.Rf;

/// <summary>One receiver as read from the registry or a direct push, already normalized and range-checked.</summary>
public sealed record ParsedReceiver(
    string ExternalKey,
    string Name,
    string Url,
    string Hostname,
    int Port,
    string? GridLocator,
    double? Latitude,
    double? Longitude,
    long? CenterFrequencyHz,
    long? BandwidthHz,
    long? RangeStartHz,
    long? RangeEndHz,
    int Users,
    int MaxUsers,
    string Software,
    string? Backend,
    string? Version,
    string? Antenna);

public sealed record RegistryParseResult(IReadOnlyList<ParsedReceiver> Receivers, int Rejected, IReadOnlyList<string> Errors)
{
    public bool HasList { get; init; } = true;
}

/// <summary>
/// Reads the sdr-list.xyz receiver list (v4 field names: <c>id</c>, <c>receiver_id</c>, <c>name</c>, <c>hostname</c>,
/// <c>port</c>, <c>bandwidth</c>, <c>users</c>, <c>max_users</c>, <c>center_frequency</c>, <c>range_start_hz</c>,
/// <c>range_end_hz</c>, <c>grid_locator</c>, <c>lat</c>/<c>lon</c>, <c>lat_jittered</c>/<c>lon_jittered</c>,
/// <c>software</c>, <c>backend</c>, <c>version</c>, <c>antenna</c>) and the same fields in direct pushes.
/// <list type="bullet">
/// <item>The list may be the root array or under <c>receivers</c>, <c>data</c>, <c>websdrs</c>, <c>results</c> or <c>items</c>.</item>
/// <item>Numbers may arrive as JSON numbers or numeric strings; anything else is ignored, never fatal.</item>
/// <item>A malformed record is skipped and counted; it never fails the batch.</item>
/// <item>No range but a center and bandwidth: range = center ± bandwidth / 2. No lat/lon: the grid square's center.</item>
/// </list>
/// Host safety (no loopback, private or link-local targets) is checked by the caller with <c>SafeUrlValidator</c>.
/// </summary>
public static class ReceiverRegistryParser
{
    public const long MaxFrequencyHz = 1_000_000_000_000; // 1 THz: anything above is junk
    public const int MaxErrors = 20;
    private static readonly string[] ListProperties = ["receivers", "data", "websdrs", "results", "items"];

    public static RegistryParseResult Parse(byte[] json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            return new RegistryParseResult([], 0, [$"Not valid JSON: {ex.Message}"]) { HasList = false };
        }

        using (document)
        {
            var list = FindList(document.RootElement);
            if (list is null)
            {
                return new RegistryParseResult([], 0, ["No receiver list in the response."]) { HasList = false };
            }

            var parsed = list.Value.EnumerateArray().Select(ParseOne).ToList();
            var multiBand = MultiBandHosts(parsed.Select(p => p.Receiver));
            var receivers = new List<ParsedReceiver>();
            var errors = new List<string>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var rejected = 0;
            var index = 0;
            foreach (var (one, error) in parsed)
            {
                index++;
                var receiver = one is not null && multiBand.Contains(one.ExternalKey)
                    ? one with { ExternalKey = FallbackKey(one.Hostname, one.Port, one.RangeStartHz, one.RangeEndHz) }
                    : one;
                if (receiver is null || !keys.Add(receiver.ExternalKey))
                {
                    rejected++;
                    if (errors.Count < MaxErrors)
                    {
                        errors.Add($"Record {index}: {error ?? "duplicate receiver"}");
                    }
                    continue;
                }
                receivers.Add(receiver);
            }
            return new RegistryParseResult(receivers, rejected, errors);
        }
    }

    /// <summary>
    /// <c>host:port</c> keys listed with more than one tuning range: a server that runs several band receivers
    /// (e.g. 80 m, 2 m and 70 cm behind one port). Each of those is keyed with its range so none is dropped as a
    /// duplicate. A host with a single receiver keeps the plain key, which a direct push (one record) also uses.
    /// </summary>
    private static HashSet<string> MultiBandHosts(IEnumerable<ParsedReceiver?> receivers) =>
        receivers
            .Where(r => r is not null && r.ExternalKey == FallbackKey(r.Hostname, r.Port, null, null))
            .GroupBy(r => r!.ExternalKey, StringComparer.Ordinal)
            .Where(g => g.Select(r => (r!.RangeStartHz, r.RangeEndHz)).Distinct().Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

    private static JsonElement? FindList(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in ListProperties)
            {
                if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
                {
                    return value;
                }
            }
        }
        return null;
    }

    /// <summary>One record; returns the reason when it cannot be used.</summary>
    public static (ParsedReceiver? Receiver, string? Error) ParseOne(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return (null, "not an object");
        }

        var (host, port, scheme) = HostAndPort(Text(item, "hostname") ?? Text(item, "host"), Integer(item, "port"));
        if (host is null)
        {
            return (null, "missing or invalid hostname");
        }
        if (port is not (> 0 and <= 65535))
        {
            return (null, "invalid port");
        }

        var receiverId = Text(item, "receiver_id")?.Trim().ToLowerInvariant();
        var url = ResolveUrl(Text(item, "url"), host, port.Value, scheme);

        var grid = NormalizeGrid(Text(item, "grid_locator") ?? Text(item, "grid") ?? Text(item, "locator"));
        var (lat, lon) = Coordinates(item, "lat", "lon") ?? Coordinates(item, "lat_jittered", "lon_jittered")
            ?? (MaidenheadConverter.Decode(grid) is { } p ? (p.Latitude, p.Longitude) : (null, null));

        var center = Frequency(item, "center_frequency");
        var bandwidth = Frequency(item, "bandwidth");
        var start = Frequency(item, "range_start_hz", allowZero: true);
        var end = Frequency(item, "range_end_hz");
        if (start is null || end is null || start > end)
        {
            (start, end) = center is { } c && bandwidth is { } bw && bw > 0 && c - bw / 2 >= 0
                ? (c - bw / 2, c + bw / 2)
                : ((long?)null, (long?)null);
        }
        else
        {
            center ??= (start + end) / 2;
            bandwidth ??= end - start;
        }

        var key = !string.IsNullOrEmpty(receiverId) && receiverId.Length <= 200 ? receiverId : FallbackKey(host, port.Value, null, null);
        var users = Math.Max(0, (int)Math.Min(Integer(item, "users") ?? 0, 100_000));
        var maxUsers = Math.Max(0, (int)Math.Min(Integer(item, "max_users") ?? 0, 100_000));
        var name = Clean(Text(item, "name"), RfModel.MaxReceiverTextLength) ?? host;

        return (new ParsedReceiver(
            key, name, url, host, port.Value, grid, lat, lon, center, bandwidth, start, end, users, maxUsers,
            Clean(Text(item, "software"), 64) ?? "Unknown",
            Clean(Text(item, "backend"), 64),
            Clean(Text(item, "version"), 64),
            Clean(Text(item, "antenna"), RfModel.MaxReceiverTextLength)), null);
    }

    /// <summary>
    /// <c>host:port</c>, plus the tuning range when one is given (see <see cref="MultiBandHosts"/>).
    /// Hashed if it would not fit the column.
    /// </summary>
    public static string FallbackKey(string host, int port, long? start, long? end)
    {
        var key = start is { } s && end is { } e ? $"{host}:{port}/{s}-{e}" : $"{host}:{port}";
        return key.Length <= RfModel.MaxExternalKeyLength
            ? key
            : "h:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    /// <summary>Host (lowercase, no scheme/path) and port; accepts <c>host</c>, <c>host:port</c> or a full URL.</summary>
    private static (string? Host, int? Port, string? Scheme) HostAndPort(string? raw, long? port)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > RfModel.MaxHostLength + 16)
        {
            return (null, null, null);
        }
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "http://" + value;
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.IdnHost) || uri.UserInfo.Length > 0)
        {
            return (null, null, null);
        }
        var explicitPort = !uri.IsDefaultPort ? uri.Port : (int?)null;
        if (port is not null && port is not (> 0 and <= 65535))
        {
            return (uri.IdnHost.ToLowerInvariant().TrimEnd('.'), null, null); // a port was given but is unusable
        }
        var resolved = port is { } p ? (int)p : explicitPort ?? uri.Port;
        var scheme = raw!.Contains("://", StringComparison.Ordinal) ? uri.Scheme : null;
        return (uri.IdnHost.ToLowerInvariant().TrimEnd('.'), resolved, scheme);
    }

    /// <summary>The record's own http(s) URL when it points at the same host, else built from host and port.</summary>
    private static string ResolveUrl(string? given, string host, int port, string? scheme)
    {
        if (Uri.TryCreate(given?.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && string.Equals(uri.IdnHost, host, StringComparison.OrdinalIgnoreCase)
            && uri.AbsoluteUri.Length <= RfModel.MaxUrlLength)
        {
            return new UriBuilder(uri) { Fragment = string.Empty }.Uri.AbsoluteUri;
        }
        var s = scheme ?? (port == 443 ? Uri.UriSchemeHttps : Uri.UriSchemeHttp);
        return new UriBuilder(s, host, port, "/").Uri.AbsoluteUri;
    }

    private static string? NormalizeGrid(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        // Registries may carry 8-character locators: keep the 6- (or 4-) character prefix this app works with.
        return MaidenheadConverter.Normalize(value.Length >= 6 ? value[..6] : value)
            ?? (value.Length >= 4 ? MaidenheadConverter.Normalize(value[..4]) : null);
    }

    private static (double?, double?)? Coordinates(JsonElement item, string latName, string lonName) =>
        Number(item, latName) is { } lat && Number(item, lonName) is { } lon
        && lat is >= -90 and <= 90 && lon is >= -180 and <= 180 && !(lat == 0 && lon == 0)
            ? (lat, lon)
            : null;

    private static long? Frequency(JsonElement item, string name, bool allowZero = false) =>
        Number(item, name) is { } value && (value > 0 || (allowZero && value == 0)) && value < MaxFrequencyHz ? (long)Math.Round(value) : null;

    private static long? Integer(JsonElement item, string name) =>
        Number(item, name) is { } value && value >= long.MinValue && value <= long.MaxValue ? (long)Math.Round(value) : null;

    private static double? Number(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            return null;
        }
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number))
        {
            return number;
        }
        if (value.ValueKind == JsonValueKind.String
            && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
        {
            return parsed;
        }
        return null;
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        } : null;

    /// <summary>Trimmed, control characters removed, truncated; null when nothing is left.</summary>
    private static string? Clean(string? value, int max)
    {
        if (value is null)
        {
            return null;
        }
        var text = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length == 0 ? null : text.Length <= max ? text : text[..max];
    }
}

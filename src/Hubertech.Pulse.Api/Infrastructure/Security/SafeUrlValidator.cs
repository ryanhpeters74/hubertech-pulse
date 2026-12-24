using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Hubertech.Pulse.Api.Infrastructure.Security;

public delegate Task<IPAddress[]> HostAddressResolver(string host, CancellationToken ct);

public sealed record SafeUrlValidationResult(bool IsAllowed, Uri? Uri, string? Reason)
{
    public static SafeUrlValidationResult Allowed(Uri uri) => new(true, uri, null);
    public static SafeUrlValidationResult Blocked(string reason, Uri? uri = null) => new(false, uri, reason);
}

/// <summary>
/// Guards server-side outbound requests against SSRF.
/// <list type="bullet">
/// <item><see cref="ValidateSyntax"/> checks scheme/shape and IP literals without touching DNS.</item>
/// <item><see cref="ValidateAsync"/> also resolves the host and rejects any non-public address.</item>
/// <item><see cref="CreateHandler"/> re-checks every address at connect time, which defeats DNS
/// rebinding and redirects to private hosts, because each new connection (including after a
/// redirect) goes through the same check against the address actually dialled.</item>
/// </list>
/// </summary>
public sealed class SafeUrlValidator
{
    public const string HttpClientName = "safe-outbound";

    private static readonly HostAddressResolver SystemResolver =
        (host, ct) => Dns.GetHostAddressesAsync(host, ct);

    private readonly HostAddressResolver _resolver;

    public SafeUrlValidator() : this(SystemResolver)
    {
    }

    public SafeUrlValidator(HostAddressResolver resolver)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <summary>Scheme, shape and IP-literal checks only. Does not perform DNS resolution.</summary>
    public static SafeUrlValidationResult ValidateSyntax(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return SafeUrlValidationResult.Blocked("URL is empty.");
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return SafeUrlValidationResult.Blocked("URL is not a valid absolute URI.");
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return SafeUrlValidationResult.Blocked($"Scheme '{uri.Scheme}' is not allowed; only http and https are permitted.", uri);
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return SafeUrlValidationResult.Blocked("URLs containing credentials are not allowed.", uri);
        }

        var host = uri.IdnHost;
        if (string.IsNullOrEmpty(host))
        {
            return SafeUrlValidationResult.Blocked("URL has no host.", uri);
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return SafeUrlValidationResult.Blocked("Loopback hosts are not allowed.", uri);
        }

        if (TryParseHostAsIp(host, out var literal) && !IsPublicAddress(literal))
        {
            return SafeUrlValidationResult.Blocked($"Address {literal} is not a public address.", uri);
        }

        return SafeUrlValidationResult.Allowed(uri);
    }

    /// <summary>Syntax checks plus DNS resolution; every resolved address must be public.</summary>
    public async Task<SafeUrlValidationResult> ValidateAsync(string? url, CancellationToken ct = default)
    {
        var syntax = ValidateSyntax(url);
        if (!syntax.IsAllowed || syntax.Uri is null)
        {
            return syntax;
        }

        var uri = syntax.Uri;
        IPAddress[] addresses;
        try
        {
            addresses = await ResolveAsync(uri.IdnHost, ct);
        }
        catch (SocketException)
        {
            return SafeUrlValidationResult.Blocked($"Host '{uri.IdnHost}' could not be resolved.", uri);
        }

        if (addresses.Length == 0)
        {
            return SafeUrlValidationResult.Blocked($"Host '{uri.IdnHost}' did not resolve to any address.", uri);
        }

        var blocked = addresses.FirstOrDefault(a => !IsPublicAddress(a));
        return blocked is null
            ? SafeUrlValidationResult.Allowed(uri)
            : SafeUrlValidationResult.Blocked($"Host '{uri.IdnHost}' resolves to non-public address {blocked}.", uri);
    }

    /// <summary>
    /// A <see cref="SocketsHttpHandler"/> whose <see cref="SocketsHttpHandler.ConnectCallback"/> resolves
    /// the host itself, refuses to connect if any resolved address is non-public, and dials the
    /// validated IP directly so a second (rebinding) DNS answer can never be used.
    /// Proxies are disabled because a proxy would make the connect-time check meaningless.
    /// </summary>
    public SocketsHttpHandler CreateHandler(int maxRedirects = 5, TimeSpan? connectTimeout = null)
    {
        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = maxRedirects > 0,
            MaxAutomaticRedirections = Math.Max(1, maxRedirects),
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.All,
            ConnectCallback = ConnectAsync,
        };
    }

    // SocketsHttpHandler calls this, so its expected failures (blocked, unreachable or timed-out hosts) pass through
    // framework code before our callers catch them. Visual Studio reports that as "user-unhandled" and freezes the
    // whole app; DebuggerNonUserCode is there to stop those breaks. It has no effect at run time.
    [DebuggerNonUserCode]
    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        var addresses = await ResolveAsync(host, ct);
        if (addresses.Length == 0)
        {
            throw new HttpRequestException($"Outbound request blocked: host '{host}' did not resolve.");
        }

        var blocked = addresses.FirstOrDefault(a => !IsPublicAddress(a));
        if (blocked is not null)
        {
            throw new HttpRequestException(
                $"Outbound request blocked: host '{host}' resolves to non-public address {blocked}.");
        }

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException($"Could not connect to '{host}:{port}'.", lastError);
    }

    [DebuggerNonUserCode] // See ConnectAsync.
    private async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        if (TryParseHostAsIp(host, out var literal))
        {
            return [literal];
        }

        return await _resolver(host, ct);
    }

    private static bool TryParseHostAsIp(string host, out IPAddress address)
    {
        var trimmed = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
        return IPAddress.TryParse(trimmed, out address!);
    }

    /// <summary>
    /// True only for globally routable unicast addresses. Blocks loopback, RFC1918, CGNAT,
    /// link-local, multicast, unspecified, broadcast, benchmarking, documentation, IPv6 ULA,
    /// site-local, and IPv4-mapped/compatible forms of any of those.
    /// </summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicIPv4(address),
            AddressFamily.InterNetworkV6 => IsPublicIPv6(address),
            _ => false,
        };
    }

    private static bool IsPublicIPv4(IPAddress address)
    {
        Span<byte> b = stackalloc byte[4];
        address.TryWriteBytes(b, out _);

        return !(
            b[0] == 0                                        // 0.0.0.0/8 "this network" (incl. unspecified)
            || b[0] == 10                                    // 10.0.0.0/8 RFC1918
            || (b[0] == 100 && (b[1] & 0xC0) == 64)          // 100.64.0.0/10 CGNAT
            || b[0] == 127                                   // 127.0.0.0/8 loopback
            || (b[0] == 169 && b[1] == 254)                  // 169.254.0.0/16 link-local / cloud metadata
            || (b[0] == 172 && (b[1] & 0xF0) == 16)          // 172.16.0.0/12 RFC1918
            || (b[0] == 192 && b[1] == 0 && b[2] == 0)       // 192.0.0.0/24 IETF protocol assignments
            || (b[0] == 192 && b[1] == 0 && b[2] == 2)       // 192.0.2.0/24 TEST-NET-1
            || (b[0] == 192 && b[1] == 168)                  // 192.168.0.0/16 RFC1918
            || (b[0] == 198 && (b[1] & 0xFE) == 18)          // 198.18.0.0/15 benchmarking
            || (b[0] == 198 && b[1] == 51 && b[2] == 100)    // 198.51.100.0/24 TEST-NET-2
            || (b[0] == 203 && b[1] == 0 && b[2] == 113)     // 203.0.113.0/24 TEST-NET-3
            || b[0] >= 224                                   // 224.0.0.0/4 multicast, 240.0.0.0/4 reserved, broadcast
        );
    }

    private static bool IsPublicIPv6(IPAddress address)
    {
        if (address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.IPv6Loopback)
            || address.IsIPv6LinkLocal      // fe80::/10
            || address.IsIPv6SiteLocal      // fec0::/10 (deprecated)
            || address.IsIPv6Multicast      // ff00::/8
            || address.IsIPv6UniqueLocal)   // fc00::/7
        {
            return false;
        }

        Span<byte> b = stackalloc byte[16];
        address.TryWriteBytes(b, out _);

        // IPv4-compatible (::a.b.c.d, deprecated) and NAT64 well-known prefix (64:ff9b::/96):
        // judge by the embedded IPv4 address.
        var firstTwelveZero = b[..12].IndexOfAnyExcept((byte)0) < 0;
        var isNat64 = b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].IndexOfAnyExcept((byte)0) < 0;
        if (firstTwelveZero || isNat64)
        {
            return IsPublicIPv4(new IPAddress(b[12..]));
        }

        // 2001:db8::/32 documentation range.
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8)
        {
            return false;
        }

        return true;
    }
}

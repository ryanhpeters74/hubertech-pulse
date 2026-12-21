using System.Globalization;

namespace Hubertech.Pulse.Api.Modules.Rf;

public enum ReceiverSoftwareFamily
{
    Other,
    OpenWebRx,
    WebSdr,
    KiwiSdr,
}

/// <summary>
/// Pre-tuned links into a receiver's own web page, using each software's documented URL syntax:
/// <list type="bullet">
/// <item>OpenWebRX / OpenWebRX+: <c>#freq={hz},mod={mode}</c> (the key is <c>mod</c>, not <c>mode</c>).</item>
/// <item>Classic WebSDR (websdr.org): <c>?tune={kHz}{MODE}</c>, e.g. <c>?tune=7074USB</c>.</item>
/// <item>KiwiSDR: <c>?f={kHz}</c>.</item>
/// <item>Anything else, or a frequency outside the receiver's range: the receiver's URL unchanged.</item>
/// </list>
/// </summary>
public static class ReceiverDeepLinkBuilder
{
    public static readonly IReadOnlyList<string> Modes = ["usb", "lsb", "cw", "am", "nfm", "fm"];

    public static string? NormalizeMode(string? mode) =>
        Modes.FirstOrDefault(m => string.Equals(m, mode?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static ReceiverSoftwareFamily FamilyOf(string? software)
    {
        var s = (software ?? string.Empty).Trim().ToLowerInvariant();
        if (s.Contains("openwebrx", StringComparison.Ordinal))
        {
            return ReceiverSoftwareFamily.OpenWebRx;
        }
        if (s.Contains("kiwi", StringComparison.Ordinal))
        {
            return ReceiverSoftwareFamily.KiwiSdr;
        }
        // "WebSDR" alone is the classic websdr.org software; PhantomSDR / NovaSDR are different programs.
        return s is "websdr" or "websdr.org" or "classic websdr" ? ReceiverSoftwareFamily.WebSdr : ReceiverSoftwareFamily.Other;
    }

    /// <param name="rangeStartHz">When both range ends are known, a frequency outside them gets the plain URL.</param>
    public static string Build(string url, string? software, long? freqHz, string? mode, long? rangeStartHz = null, long? rangeEndHz = null)
    {
        if (freqHz is not { } hz || hz <= 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (rangeStartHz is { } start && rangeEndHz is { } end && (hz < start || hz > end)))
        {
            return url;
        }

        var normalizedMode = NormalizeMode(mode);
        var baseUrl = new UriBuilder(uri) { Fragment = string.Empty }.Uri.AbsoluteUri;
        var kHz = (hz / 1000m).ToString("0.###", CultureInfo.InvariantCulture);
        switch (FamilyOf(software))
        {
            case ReceiverSoftwareFamily.OpenWebRx:
                return normalizedMode is null
                    ? $"{baseUrl}#freq={hz.ToString(CultureInfo.InvariantCulture)}"
                    : $"{baseUrl}#freq={hz.ToString(CultureInfo.InvariantCulture)},mod={normalizedMode}";
            case ReceiverSoftwareFamily.WebSdr:
                return AppendQuery(baseUrl, "tune=" + kHz + (normalizedMode?.ToUpperInvariant() ?? string.Empty));
            case ReceiverSoftwareFamily.KiwiSdr:
                return AppendQuery(baseUrl, "f=" + kHz);
            default:
                return url;
        }
    }

    private static string AppendQuery(string url, string pair) => url + (url.Contains('?') ? "&" : "?") + pair;
}

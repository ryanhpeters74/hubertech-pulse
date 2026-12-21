using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Hubertech.Pulse.Api.Modules.Rf;
using ZstdSharp;

namespace Hubertech.Pulse.Api.Infrastructure.Rf.Streaming;

/// <summary>
/// The UberSDR wire protocol, written clean-room from the specification recorded for this feature (no UberSDR code
/// was copied or translated). Audio uses protocol version 3 with <c>format=pcm-zstd</c>: every binary message is one
/// zstd frame holding a little-endian "PC" (full) or "PM" (minimal) header followed by big-endian int16 samples.
/// The spectrum uses the float32 "SPEC" frames of <c>/ws/user-spectrum</c> version 1, with gzip JSON for
/// configuration and errors.
/// </summary>
public static class UberSdrProtocol
{
    public const int AudioProtocolVersion = 3;
    public const string AudioFormat = "pcm-zstd";

    /// <summary>Public modes only; the wide IQ modes need a bypass password and are never requested.</summary>
    public static readonly IReadOnlyList<string> Modes = ["usb", "lsb", "am", "sam", "cwu", "cwl", "nfm", "fm"];

    /// <summary>Bin width the spectrum opens with: 100 Hz per bin shows about 200 kHz around the tuned frequency.</summary>
    public const double InitialBinBandwidthHz = 100;

    public const int MaxDecodedMessageBytes = 1024 * 1024;

    public static bool IsSupportedMode(string? mode) => mode is not null && Modes.Contains(mode);

    /// <summary>The passband a mode opens with when nothing narrower was asked for.</summary>
    public static (int Low, int High) DefaultPassband(string mode) => mode switch
    {
        "usb" => (50, 2700),
        "lsb" => (-2700, -50),
        "am" or "sam" => (-5000, 5000),
        "cwu" or "cwl" => (-200, 200),
        "fm" => (-8000, 8000),
        "nfm" => (-5000, 5000),
        _ => (50, 3000),
    };

    // ------------------------------------------------------------------ URLs

    /// <summary>The receiver's origin (scheme, host, port) from its URL, falling back to http://host:port.</summary>
    public static Uri BaseUri(LiveReceiverNode node)
    {
        if (Uri.TryCreate(node.Url, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps))
        {
            return new UriBuilder(url.Scheme, url.Host, url.Port).Uri;
        }
        return new UriBuilder(Uri.UriSchemeHttp, node.Hostname, node.Port > 0 ? node.Port : 80).Uri;
    }

    public static Uri ConnectionUri(Uri baseUri) => new(baseUri, "/connection");

    /// <summary>
    /// The one redirect the relay follows: a station behind a reverse proxy that moves plain http to https on the same
    /// host (301/302/307/308). Returns the https origin, or null for any other redirect (another host, a downgrade).
    /// </summary>
    public static Uri? HttpsUpgrade(Uri baseUri, int statusCode, Uri? location)
    {
        if (statusCode is not (301 or 302 or 307 or 308) || location is null || baseUri.Scheme != Uri.UriSchemeHttp)
        {
            return null;
        }
        var target = location.IsAbsoluteUri ? location : new Uri(baseUri, location);
        return target.Scheme == Uri.UriSchemeHttps && string.Equals(target.IdnHost, baseUri.IdnHost, StringComparison.OrdinalIgnoreCase)
            ? new UriBuilder(Uri.UriSchemeHttps, baseUri.Host, target.Port).Uri
            : null;
    }

    public static Uri AudioSocketUri(Uri baseUri, string sessionId, long frequencyHz, string mode, int low, int high) =>
        Socket(baseUri, "/ws", string.Create(CultureInfo.InvariantCulture,
            $"frequency={frequencyHz}&mode={mode}&format={AudioFormat}&version={AudioProtocolVersion}&user_session_id={sessionId}&bandwidthLow={low}&bandwidthHigh={high}"));

    public static Uri SpectrumSocketUri(Uri baseUri, string sessionId, long frequencyHz, double binBandwidthHz) =>
        Socket(baseUri, "/ws/user-spectrum", string.Create(CultureInfo.InvariantCulture,
            $"user_session_id={sessionId}&frequency={frequencyHz}&bin_bandwidth={binBandwidthHz}"));

    private static Uri Socket(Uri baseUri, string path, string query) =>
        new UriBuilder(baseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws", baseUri.Host, baseUri.Port, path) { Query = query }.Uri;

    // ------------------------------------------------------------------ handshake

    public static string ConnectionRequestJson(string sessionId) =>
        JsonSerializer.Serialize(new Dictionary<string, string> { ["user_session_id"] = sessionId });

    /// <summary>
    /// Reads the <c>POST /connection</c> answer. Returns null when the session is allowed, else the state and reason
    /// to show: 503 = every listener slot taken, 403 with a password reason = password needed, 403 otherwise or 410 =
    /// refused (ban or kick), 429 = rate limited.
    /// </summary>
    public static (StreamState State, string Detail)? ReadConnectionAnswer(int statusCode, string? body)
    {
        bool? allowed = null;
        string? reason = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("allowed", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        allowed = a.GetBoolean();
                    }
                    if (doc.RootElement.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String)
                    {
                        reason = r.GetString();
                    }
                }
            }
        }
        catch (JsonException)
        {
            // An unreadable body falls through to the status code.
        }

        if (statusCode is >= 200 and < 300 && allowed != false)
        {
            return allowed == true ? null : (StreamState.Unsupported, "The receiver did not answer the UberSDR connection check.");
        }

        var detail = string.IsNullOrWhiteSpace(reason) ? $"The receiver refused the session (HTTP {statusCode})." : reason!;
        return statusCode switch
        {
            503 => (StreamState.SlotFull, detail),
            429 => (StreamState.RateLimited, detail),
            403 when detail.Contains("password", StringComparison.OrdinalIgnoreCase) => (StreamState.AuthRequired, detail),
            403 or 410 or 401 => (StreamState.Refused, detail),
            404 or 405 => (StreamState.Unsupported, "This receiver does not speak the UberSDR protocol."),
            _ => (StreamState.Error, detail),
        };
    }

    /// <summary>Maps a refused WebSocket upgrade (status from the HTTP response) to a state.</summary>
    public static StreamState UpgradeRefusalState(int statusCode) => statusCode switch
    {
        503 => StreamState.SlotFull,
        429 => StreamState.RateLimited,
        401 or 403 or 410 => StreamState.Refused,
        404 => StreamState.Unsupported,
        0 => StreamState.Offline,
        _ => StreamState.Error,
    };

    // ------------------------------------------------------------------ control messages

    public static string TuneJson(long frequencyHz, string mode, int low, int high) => JsonSerializer.Serialize(new
    {
        type = "tune",
        frequency = frequencyHz,
        mode,
        bandwidthLow = low,
        bandwidthHigh = high,
    });

    public const string PingJson = """{"type":"ping"}""";

    public static string SpectrumPanJson(long centerHz) => JsonSerializer.Serialize(new { type = "pan", frequency = centerHz });

    // ------------------------------------------------------------------ framing helpers

    private static ReadOnlySpan<byte> ZstdMagic => [0x28, 0xB5, 0x2F, 0xFD];
    private static ReadOnlySpan<byte> SpecMagic => "SPEC"u8;

    public static bool IsZstdFrame(ReadOnlySpan<byte> data) => data.StartsWith(ZstdMagic);

    public static bool IsGzip(ReadOnlySpan<byte> data) => data.Length >= 2 && data[0] == 0x1F && data[1] == 0x8B;

    public static byte[] Unzstd(ReadOnlySpan<byte> frame)
    {
        using var input = new MemoryStream(frame.ToArray());
        using var stream = new DecompressionStream(input);
        return ReadCapped(stream);
    }

    public static byte[] Gunzip(ReadOnlySpan<byte> data)
    {
        using var input = new MemoryStream(data.ToArray());
        using var stream = new GZipStream(input, CompressionMode.Decompress);
        return ReadCapped(stream);
    }

    private static byte[] ReadCapped(Stream stream)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            if (output.Length + read > MaxDecodedMessageBytes)
            {
                throw new InvalidDataException("Decompressed receiver message exceeds the 1 MB limit.");
            }
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    /// <summary>Reads <c>type</c>, <c>error</c> and <c>status</c> from a JSON control message; null when it is not JSON.</summary>
    public static (string Type, string? Error, int Status, JsonElement Root)? ReadJsonMessage(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var doc = JsonDocument.Parse(utf8.ToArray());
            var root = doc.RootElement.Clone();
            doc.Dispose();
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String)
            {
                return null;
            }
            var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            var status = root.TryGetProperty("status", out var s) && s.TryGetInt32(out var code) ? code : 0;
            return (t.GetString()!, error, status, root);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Utf8(ReadOnlySpan<byte> data) => Encoding.UTF8.GetString(data);
}

/// <summary>Decodes audio messages (protocol version 1–3, zstd or uncompressed) into little-endian PCM.</summary>
public sealed class UberSdrAudioDecoder
{
    public const ushort FullMagic = 0x5043;
    public const ushort MinimalMagic = 0x504D;
    public const int FullHeaderV1 = 29;
    public const int FullHeaderV2 = 37;
    public const int MinimalHeader = 13;

    public int SampleRate { get; private set; }
    public int Channels { get; private set; }

    /// <summary>
    /// Returns the samples as little-endian int16, and whether the sample rate or channel count changed. Null for a
    /// message that carries no audio (an unknown magic, or a minimal packet before any full header).
    /// </summary>
    public (byte[] Pcm, bool FormatChanged)? Decode(ReadOnlySpan<byte> message)
    {
        var packet = UberSdrProtocol.IsZstdFrame(message) ? UberSdrProtocol.Unzstd(message) : message.ToArray();
        if (packet.Length < 3)
        {
            return null;
        }

        var magic = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        int headerSize;
        var changed = false;
        if (magic == FullMagic)
        {
            var version = packet[2];
            headerSize = version >= 2 ? FullHeaderV2 : FullHeaderV1;
            if (packet.Length < headerSize)
            {
                return null;
            }
            var rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(20));
            int channels = packet[24];
            if (rate <= 0 || channels is < 1 or > 2)
            {
                return null;
            }
            changed = rate != SampleRate || channels != Channels;
            SampleRate = rate;
            Channels = channels;
        }
        else if (magic == MinimalMagic)
        {
            if (SampleRate == 0 || packet.Length < MinimalHeader)
            {
                return null;
            }
            headerSize = MinimalHeader;
        }
        else
        {
            return null;
        }

        var payload = packet.AsSpan(headerSize);
        var frameBytes = 2 * Channels;
        var usable = payload.Length - payload.Length % frameBytes;
        var pcm = new byte[usable];
        for (var i = 0; i < usable; i += 2)
        {
            // Big-endian on the wire, little-endian for the browser.
            pcm[i] = payload[i + 1];
            pcm[i + 1] = payload[i];
        }
        return (pcm, changed);
    }
}

/// <summary>
/// Rebuilds the spectrum from "SPEC" frames: full frames replace the bins, delta frames patch them (indexed in raw FFT
/// order), and every frame comes out in ascending frequency order.
/// </summary>
public sealed class UberSdrSpectrumDecoder
{
    public const int HeaderSize = 22;
    public const byte FlagFull = 0x01;
    public const byte FlagDelta = 0x02;

    private float[] _raw = [];

    public double BinBandwidthHz { get; private set; }

    public void ApplyConfig(JsonElement config)
    {
        if (config.TryGetProperty("binBandwidth", out var bw) && bw.TryGetDouble(out var value) && value > 0)
        {
            BinBandwidthHz = value;
        }
    }

    /// <summary>Returns a frame, or null for a delta before any full frame or a malformed message.</summary>
    public SpectrumFrameEvent? Decode(ReadOnlySpan<byte> message)
    {
        if (message.Length < HeaderSize || !message.StartsWith("SPEC"u8))
        {
            return null;
        }
        var flags = message[5];
        var centerHz = (double)BinaryPrimitives.ReadUInt64LittleEndian(message[14..]);
        var body = message[HeaderSize..];

        if (flags == FlagFull)
        {
            var count = body.Length / 4;
            if (count == 0)
            {
                return null;
            }
            if (_raw.Length != count)
            {
                _raw = new float[count];
            }
            for (var i = 0; i < count; i++)
            {
                _raw[i] = BinaryPrimitives.ReadSingleLittleEndian(body[(i * 4)..]);
            }
        }
        else if (flags == FlagDelta)
        {
            if (_raw.Length == 0 || body.Length < 2)
            {
                return null;
            }
            var changes = BinaryPrimitives.ReadUInt16LittleEndian(body);
            var entries = body[2..];
            if (entries.Length < changes * 6)
            {
                return null;
            }
            for (var i = 0; i < changes; i++)
            {
                var entry = entries[(i * 6)..];
                var index = BinaryPrimitives.ReadUInt16LittleEndian(entry);
                if (index < _raw.Length)
                {
                    _raw[index] = BinaryPrimitives.ReadSingleLittleEndian(entry[2..]);
                }
            }
        }
        else
        {
            return null;
        }

        return new SpectrumFrameEvent(centerHz, _raw.Length * BinBandwidthHz, Ascending(_raw));
    }

    /// <summary>[DC..+Nyquist, −Nyquist..DC] → ascending frequency.</summary>
    public static float[] Ascending(float[] raw)
    {
        var half = raw.Length / 2;
        var output = new float[raw.Length];
        Array.Copy(raw, half, output, 0, raw.Length - half);
        Array.Copy(raw, 0, output, raw.Length - half, half);
        return output;
    }
}

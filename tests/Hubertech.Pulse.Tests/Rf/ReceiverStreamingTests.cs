using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Hubertech.Pulse.Api.Infrastructure.Rf.Streaming;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Modules.Rf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Tests.Rf;

/// <summary>Byte-level checks of the clean-room UberSDR codec against frames built from the recorded specification.</summary>
public class UberSdrProtocolTests
{
    [Fact]
    public void Audio_full_then_minimal_packets_decode_big_endian_samples_to_little_endian()
    {
        var decoder = new UberSdrAudioDecoder();

        var first = decoder.Decode(MockUberSdr.Zstd(MockUberSdr.FullAudioPacket(12_000, 1, [1, -2])));
        var second = decoder.Decode(MockUberSdr.Zstd(MockUberSdr.MinimalAudioPacket([3])));

        Assert.Equal(new byte[] { 0x01, 0x00, 0xFE, 0xFF }, first!.Value.Pcm);
        Assert.True(first.Value.FormatChanged);
        Assert.Equal((12_000, 1), (decoder.SampleRate, decoder.Channels));
        Assert.Equal(new byte[] { 0x03, 0x00 }, second!.Value.Pcm);
        Assert.False(second.Value.FormatChanged);
    }

    [Fact]
    public void Audio_minimal_packet_before_any_full_header_and_unknown_magic_carry_no_audio()
    {
        var decoder = new UberSdrAudioDecoder();

        Assert.Null(decoder.Decode(MockUberSdr.MinimalAudioPacket([3])));
        Assert.Null(decoder.Decode("PCM4xxxxxxxxxxxxxxxx"u8));
    }

    [Fact]
    public void Spectrum_full_and_delta_frames_come_out_in_ascending_frequency_with_span_from_config()
    {
        var decoder = new UberSdrSpectrumDecoder();
        decoder.ApplyConfig(JsonDocument.Parse("""{"type":"config","binCount":4,"binBandwidth":100}""").RootElement);

        Assert.Null(decoder.Decode(MockUberSdr.SpecDelta(7_100_000, (0, 9f))));
        var full = decoder.Decode(MockUberSdr.SpecFull(7_100_000, [0f, 1f, 2f, 3f]))!;
        var delta = decoder.Decode(MockUberSdr.SpecDelta(7_100_000, (0, 9f)))!;

        Assert.Equal([2f, 3f, 0f, 1f], full.Bins);
        Assert.Equal((7_100_000d, 400d), (full.CenterHz, full.SpanHz));
        Assert.Equal([2f, 3f, 9f, 1f], delta.Bins);
    }

    [Theory]
    [InlineData(200, """{"allowed":true}""", null)]
    [InlineData(503, """{"allowed":false,"reason":"Maximum unique users reached (20 of 20)"}""", StreamState.SlotFull)]
    [InlineData(403, """{"allowed":false,"reason":"This receiver requires a password to access"}""", StreamState.AuthRequired)]
    [InlineData(403, """{"allowed":false,"reason":"Your IP address has been banned"}""", StreamState.Refused)]
    [InlineData(410, """{"allowed":false,"reason":"Your session has been terminated. Please refresh the page."}""", StreamState.Refused)]
    [InlineData(429, """{"allowed":false,"reason":"Rate limit exceeded. Please wait before trying again."}""", StreamState.RateLimited)]
    [InlineData(404, "<html>", StreamState.Unsupported)]
    public void Connection_check_answers_map_to_explicit_states(int status, string body, StreamState? expected)
    {
        var answer = UberSdrProtocol.ReadConnectionAnswer(status, body);

        Assert.Equal(expected, answer?.State);
    }

    [Theory]
    [InlineData(301, "https://UberSDR.k3fef.example/connection", "https://ubersdr.k3fef.example/")]
    [InlineData(308, "https://ubersdr.k3fef.example:8443/connection", "https://ubersdr.k3fef.example:8443/")]
    [InlineData(301, "https://evil.example/connection", null)]
    [InlineData(301, "http://ubersdr.k3fef.example:8080/connection", null)]
    [InlineData(200, "https://ubersdr.k3fef.example/connection", null)]
    public void Only_an_http_to_https_redirect_on_the_same_host_is_followed(int status, string location, string? expected)
    {
        var upgraded = UberSdrProtocol.HttpsUpgrade(new Uri("http://ubersdr.k3fef.example/"), status, new Uri(location));

        Assert.Equal(expected, upgraded?.AbsoluteUri);
        if (upgraded is not null)
        {
            Assert.StartsWith("wss://", UberSdrProtocol.AudioSocketUri(upgraded, "u", 1, "usb", 50, 2700).AbsoluteUri);
        }
    }

    [Fact]
    public void Socket_urls_follow_the_receiver_origin_and_request_protocol_version_3()
    {
        var node = LiveReceiverHost.Node("na5b.com");
        node.Url = "http://na5b.com:8080/";

        var baseUri = UberSdrProtocol.BaseUri(node);
        var audio = UberSdrProtocol.AudioSocketUri(baseUri, "u-1", 7_074_000, "usb", 50, 2700);
        var spectrum = UberSdrProtocol.SpectrumSocketUri(baseUri, "u-1", 7_074_000, 100);

        Assert.Equal("ws://na5b.com:8080/ws?frequency=7074000&mode=usb&format=pcm-zstd&version=3&user_session_id=u-1&bandwidthLow=50&bandwidthHigh=2700", audio.AbsoluteUri);
        Assert.Equal("ws://na5b.com:8080/ws/user-spectrum?user_session_id=u-1&frequency=7074000&bin_bandwidth=100", spectrum.AbsoluteUri);
        Assert.Equal("""{"type":"tune","frequency":7074000,"mode":"usb","bandwidthLow":50,"bandwidthHigh":2700}""",
            UberSdrProtocol.TuneJson(7_074_000, "usb", 50, 2700));
    }
}

public class ReceiverStreamingApiTests
{
    private const long Freq = 7_074_000;

    [Fact]
    public async Task Capabilities_are_supported_only_for_online_UberSDR_nodes()
    {
        await using var mock = await MockUberSdr.StartAsync();
        await using var factory = StreamHost.Create(mock);
        var uber = StreamHost.UberNode("k1ra.example.com");
        var offline = StreamHost.UberNode("na5b.example.com", online: false);
        var others = new[] { "9Z SDR+ V1.0", "KiwiSDR", "OpenWebRX", "WebSDR" }
            .Select((s, i) => LiveReceiverHost.Node($"other{i}.example.com", software: s)).ToArray();
        await factory.AddNodesAsync([uber, offline, .. others]);
        var client = factory.CreateClient();

        var ok = await client.GetFromJsonAsync<StreamCapabilitiesDto>($"/api/rf/stream/capabilities?receiverId={uber.Id}");
        Assert.True(ok!.Supported);
        Assert.Equal(UberSdrStreamAdapter.Key, ok.AdapterKey);
        Assert.Contains("usb", ok.Modes);
        Assert.DoesNotContain("iq48", ok.Modes);

        var down = await client.GetFromJsonAsync<StreamCapabilitiesDto>($"/api/rf/stream/capabilities?receiverId={offline.Id}");
        Assert.False(down!.Supported);
        Assert.Contains("offline", down.Reason);
        foreach (var node in others)
        {
            var dto = await client.GetFromJsonAsync<StreamCapabilitiesDto>($"/api/rf/stream/capabilities?receiverId={node.Id}");
            Assert.False(dto!.Supported);
            Assert.Contains(node.Software, dto.Reason);
            Assert.Empty(dto.Modes);
        }

        var list = await client.GetFromJsonAsync<JsonElement>("/api/rf/receivers?onlineOnly=false");
        var flags = list.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetGuid(), i => i.GetProperty("liveTuning").GetBoolean());
        Assert.True(flags[uber.Id]);
        Assert.False(flags[offline.Id]);
        Assert.All(others, n => Assert.False(flags[n.Id]));
    }

    [Fact]
    public async Task Stream_and_capabilities_refuse_non_loopback_callers_with_403()
    {
        await using var mock = await MockUberSdr.StartAsync();
        await using var factory = StreamHost.Create(mock);
        var node = StreamHost.UberNode("k1ra.example.com");
        await factory.AddNodesAsync(node);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(PulseApiFactory.RemoteIpHeader, "203.0.113.7");

        var stream = await client.GetAsync($"/api/rf/stream?receiverId={node.Id}&freqHz={Freq}&mode=usb");
        var caps = await client.GetAsync($"/api/rf/stream/capabilities?receiverId={node.Id}");

        Assert.Equal(HttpStatusCode.Forbidden, stream.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, caps.StatusCode);

        var ws = factory.Server.CreateWebSocketClient();
        ws.ConfigureRequest = r => r.Headers[PulseApiFactory.RemoteIpHeader] = "::ffff:203.0.113.7";
        await Assert.ThrowsAnyAsync<Exception>(() => ws.ConnectAsync(StreamHost.StreamUri(node.Id), CancellationToken.None));
        Assert.Empty(mock.Requests);
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("rx.internal")]
    public async Task Rows_pointing_at_private_or_loopback_hosts_are_never_dialled(string host)
    {
        await using var mock = await MockUberSdr.StartAsync();
        await using var factory = StreamHost.Create(mock);
        var node = StreamHost.UberNode(host);
        await factory.AddNodesAsync(node);

        var ws = factory.Server.CreateWebSocketClient();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => ws.ConnectAsync(StreamHost.StreamUri(node.Id), CancellationToken.None));

        Assert.Contains("400", error.Message);
        Assert.Empty(mock.Requests);
        Assert.Equal(0, factory.Services.GetRequiredService<ReceiverStreamGate>().Active);
    }

    [Fact]
    public async Task Relay_forwards_spectrum_audio_and_tuning_and_sends_controls_upstream()
    {
        await using var mock = await MockUberSdr.StartAsync();
        await using var factory = StreamHost.Create(mock);
        var node = StreamHost.UberNode("k1ra.example.com");
        await factory.AddNodesAsync(node);

        using var browser = await factory.Server.CreateWebSocketClient().ConnectAsync(StreamHost.StreamUri(node.Id), CancellationToken.None);
        var reader = new BrowserReader(browser);

        var open = await reader.JsonAsync("open");
        Assert.Equal(UberSdrStreamAdapter.Key, open.GetProperty("adapterKey").GetString());
        var format = await reader.JsonAsync("audioFormat");
        Assert.Equal((12_000, 1, "s16le"), (format.GetProperty("sampleRate").GetInt32(), format.GetProperty("channels").GetInt32(), format.GetProperty("encoding").GetString()));

        var audio = await reader.BinaryAsync(RfStreamEndpoints.AudioTag);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(audio.AsSpan(2)));
        Assert.Equal(12_000u, BinaryPrimitives.ReadUInt32LittleEndian(audio.AsSpan(4)));
        Assert.Equal(new byte[] { 0x01, 0x00, 0xFE, 0xFF }, audio[RfStreamEndpoints.AudioHeaderBytes..]);

        var spectrum = await reader.BinaryAsync(RfStreamEndpoints.SpectrumTag, b => BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(32)) == 9f);
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(spectrum.AsSpan(4)));
        Assert.Equal(7_100_000d, BinaryPrimitives.ReadDoubleLittleEndian(spectrum.AsSpan(8)));
        Assert.Equal(400d, BinaryPrimitives.ReadDoubleLittleEndian(spectrum.AsSpan(16)));
        var bins = Enumerable.Range(0, 4).Select(i => BinaryPrimitives.ReadSingleLittleEndian(spectrum.AsSpan(24 + i * 4))).ToArray();
        Assert.Equal([2f, 3f, 9f, 1f], bins);

        await StreamHost.SendAsync(browser, new { type = "setFrequency", frequencyHz = 14_074_000 });
        var tuned = await reader.JsonAsync("tuned", t => t.GetProperty("freqHz").GetInt64() == 14_074_000);
        Assert.Equal("usb", tuned.GetProperty("mode").GetString());
        await StreamHost.SendAsync(browser, new { type = "setMode", mode = "lsb" });
        await reader.JsonAsync("tuned", t => t.GetProperty("mode").GetString() == "lsb");

        await StreamHost.WaitUntilAsync(() => mock.AudioMessages.Any(m => m.Contains("\"mode\":\"lsb\"")));
        Assert.Contains(mock.AudioMessages, m => m == """{"type":"tune","frequency":14074000,"mode":"usb","bandwidthLow":50,"bandwidthHigh":2700}""");
        Assert.Contains(mock.AudioMessages, m => m == """{"type":"tune","frequency":14074000,"mode":"lsb","bandwidthLow":-2700,"bandwidthHigh":-50}""");
        Assert.Contains(mock.SpectrumMessages, m => m == """{"type":"pan","frequency":14074000}""");
        var connect = Assert.Single(mock.Requests, r => r.StartsWith("POST /connection"));
        var audioSocket = Assert.Single(mock.Requests, r => r.StartsWith("WS /ws?"));
        Assert.Contains("version=3", audioSocket);
        Assert.Contains("format=pcm-zstd", audioSocket);
        var spectrumSocket = Assert.Single(mock.Requests, r => r.StartsWith("WS /ws/user-spectrum?"));
        var sessionId = mock.SessionIds.Single();
        Assert.Contains(sessionId, audioSocket);
        Assert.Contains(sessionId, spectrumSocket);
    }

    [Fact]
    public async Task Audio_off_keeps_the_spectrum_but_forwards_no_pcm()
    {
        await using var mock = await MockUberSdr.StartAsync();
        await using var factory = StreamHost.Create(mock);
        var node = StreamHost.UberNode("k1ra.example.com");
        await factory.AddNodesAsync(node);

        using var browser = await factory.Server.CreateWebSocketClient().ConnectAsync(StreamHost.StreamUri(node.Id, audio: false), CancellationToken.None);
        var reader = new BrowserReader(browser);

        await reader.BinaryAsync(RfStreamEndpoints.SpectrumTag, b => BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(32)) == 9f);
        await Task.Delay(200);
        Assert.DoesNotContain(reader.Seen, m => m.Binary is { Length: > 0 } b && b[0] == RfStreamEndpoints.AudioTag);
    }

    [Fact]
    public async Task Only_one_session_at_a_time_and_closing_the_browser_frees_the_upstream_slot_at_once()
    {
        await using var mock = await MockUberSdr.StartAsync();
        await using var factory = StreamHost.Create(mock);
        var node = StreamHost.UberNode("k1ra.example.com");
        await factory.AddNodesAsync(node);
        var gate = factory.Services.GetRequiredService<ReceiverStreamGate>();

        var first = await factory.Server.CreateWebSocketClient().ConnectAsync(StreamHost.StreamUri(node.Id), CancellationToken.None);
        await new BrowserReader(first).JsonAsync("open");
        Assert.Equal(2, mock.OpenSockets);

        var refused = await Assert.ThrowsAnyAsync<Exception>(() =>
            factory.Server.CreateWebSocketClient().ConnectAsync(StreamHost.StreamUri(node.Id), CancellationToken.None));
        Assert.Contains("429", refused.Message);
        Assert.Single(mock.Requests, r => r.StartsWith("POST /connection"));

        await first.CloseAsync(WebSocketCloseStatus.NormalClosure, "stop", CancellationToken.None);
        await StreamHost.WaitUntilAsync(() => mock.OpenSockets == 0 && gate.Active == 0);
    }

    [Fact]
    public async Task Application_shutdown_closes_the_upstream_sockets()
    {
        await using var mock = await MockUberSdr.StartAsync();
        await using var factory = StreamHost.Create(mock);
        var node = StreamHost.UberNode("k1ra.example.com");
        await factory.AddNodesAsync(node);

        using var browser = await factory.Server.CreateWebSocketClient().ConnectAsync(StreamHost.StreamUri(node.Id), CancellationToken.None);
        await new BrowserReader(browser).JsonAsync("open");
        Assert.Equal(2, mock.OpenSockets);

        factory.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        await StreamHost.WaitUntilAsync(() => mock.OpenSockets == 0);
    }

    [Theory]
    [InlineData(503, "Maximum unique users reached (20 of 20)", "slotFull")]
    [InlineData(403, "This receiver requires a password to access", "authRequired")]
    public async Task A_refused_connection_check_is_reported_and_releases_the_session(int status, string reason, string state)
    {
        await using var mock = await MockUberSdr.StartAsync();
        mock.ConnectionStatus = status;
        mock.ConnectionReason = reason;
        await using var factory = StreamHost.Create(mock);
        var node = StreamHost.UberNode("k1ra.example.com");
        await factory.AddNodesAsync(node);

        using var browser = await factory.Server.CreateWebSocketClient().ConnectAsync(StreamHost.StreamUri(node.Id), CancellationToken.None);
        var reader = new BrowserReader(browser);

        var refused = await reader.JsonAsync("status", s => s.GetProperty("state").GetString() == state);
        Assert.Equal(reason, refused.GetProperty("detail").GetString());
        await StreamHost.WaitUntilAsync(() => factory.Services.GetRequiredService<ReceiverStreamGate>().Active == 0);
        Assert.DoesNotContain(mock.Requests, r => r.StartsWith("WS "));
    }

    [Fact]
    public async Task An_unreachable_receiver_is_reported_offline()
    {
        await using var mock = await MockUberSdr.StartAsync();
        var port = mock.Port;
        await mock.DisposeAsync(); // nothing listens there any more
        await using var factory = StreamHost.Create(port);
        var node = StreamHost.UberNode("k1ra.example.com");
        await factory.AddNodesAsync(node);

        using var browser = await factory.Server.CreateWebSocketClient().ConnectAsync(StreamHost.StreamUri(node.Id), CancellationToken.None);

        await new BrowserReader(browser).JsonAsync("status", s => s.GetProperty("state").GetString() == "offline");
    }

    [Fact]
    public async Task Streaming_disabled_refuses_with_409_and_capabilities_say_why()
    {
        await using var mock = await MockUberSdr.StartAsync();
        await using var factory = StreamHost.Create(mock, new Dictionary<string, string?> { ["RfBench:Streaming:Enabled"] = "false" });
        var node = StreamHost.UberNode("k1ra.example.com");
        await factory.AddNodesAsync(node);

        var caps = await factory.CreateClient().GetFromJsonAsync<StreamCapabilitiesDto>($"/api/rf/stream/capabilities?receiverId={node.Id}");
        var error = await Assert.ThrowsAnyAsync<Exception>(() => factory.Server.CreateWebSocketClient().ConnectAsync(StreamHost.StreamUri(node.Id), CancellationToken.None));

        Assert.False(caps!.Supported);
        Assert.Contains("turned off", caps.Reason);
        Assert.Contains("409", error.Message);
        Assert.Empty(mock.Requests);
    }

    [Fact]
    public void Session_cap_is_clamped_to_two()
    {
        var options = new ReceiverStreamingOptions { MaxConcurrentSessions = 50 };
        options.Normalize();

        Assert.Equal(2, options.MaxConcurrentSessions);
    }
}

internal static class StreamHost
{
    public static PulseApiFactory Create(MockUberSdr mock, IDictionary<string, string?>? settings = null) => Create(mock.Port, settings);

    public static PulseApiFactory Create(int port, IDictionary<string, string?>? settings = null) => new()
    {
        Settings = settings ?? new Dictionary<string, string?>(),
        ConfigureServices = services =>
        {
            // Public answers for ordinary names; ".internal" names resolve privately (DNS-based SSRF).
            services.AddSingleton(new SafeUrlValidator((host, _) => Task.FromResult(
                host.EndsWith(".internal", StringComparison.Ordinal) ? [IPAddress.Parse("192.168.1.10")] : new[] { IPAddress.Parse("93.184.216.34") })));
            services.AddSingleton<ReceiverStreamTransport>(sp => new LocalTransport(port,
                sp.GetRequiredService<SafeUrlValidator>(), sp.GetRequiredService<IOptions<ReceiverStreamingOptions>>()));
        },
    };

    public static LiveReceiverNode UberNode(string host, bool online = true)
    {
        var node = LiveReceiverHost.Node(host, software: "UberSDR", online: online);
        node.Url = $"http://{host}/";
        node.Port = 80;
        return node;
    }

    public static Uri StreamUri(Guid id, bool audio = true) =>
        new($"ws://localhost{RfStreamEndpoints.StreamRoute}?receiverId={id}&freqHz=7074000&mode=usb&audio={(audio ? "true" : "false")}");

    public static Task SendAsync(WebSocket socket, object message) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, CancellationToken.None);

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Condition not met in time.");
            }
            await Task.Delay(20);
        }
    }

    /// <summary>Dials the mock receiver on loopback whatever host the URL names (the real transport refuses loopback).</summary>
    private sealed class LocalTransport(int port, SafeUrlValidator validator, IOptions<ReceiverStreamingOptions> options)
        : ReceiverStreamTransport(validator, options)
    {
        public override HttpMessageInvoker CreateInvoker() => new(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        }, disposeHandler: true);
    }
}

internal sealed class BrowserReader(WebSocket socket)
{
    public sealed record Message(JsonElement? Json, byte[]? Binary);

    public List<Message> Seen { get; } = [];

    public async Task<JsonElement> JsonAsync(string type, Func<JsonElement, bool>? match = null)
    {
        var message = await NextAsync(m => m.Json is { } j && j.GetProperty("type").GetString() == type && (match is null || match(j)));
        return message.Json!.Value;
    }

    public async Task<byte[]> BinaryAsync(byte tag, Func<byte[], bool>? match = null)
    {
        var message = await NextAsync(m => m.Binary is { Length: > 0 } b && b[0] == tag && (match is null || match(b)));
        return message.Binary!;
    }

    private async Task<Message> NextAsync(Func<Message, bool> predicate)
    {
        var existing = Seen.FirstOrDefault(predicate);
        if (existing is not null)
        {
            return existing;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[256 * 1024];
        while (true)
        {
            using var data = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, timeout.Token);
                data.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                Assert.Fail("The relay closed before the expected message arrived.");
            }
            var message = result.MessageType == WebSocketMessageType.Text
                ? new Message(JsonDocument.Parse(data.ToArray()).RootElement.Clone(), null)
                : new Message(null, data.ToArray());
            Seen.Add(message);
            if (predicate(message))
            {
                return message;
            }
        }
    }
}

/// <summary>A local stand-in for an UberSDR receiver that speaks the recorded wire format. No volunteer receiver is touched.</summary>
internal sealed class MockUberSdr : IAsyncDisposable
{
    private WebApplication _app = null!;
    private int _openSockets;

    public int Port { get; private set; }
    public int ConnectionStatus { get; set; } = 200;
    public string ConnectionReason { get; set; } = "";
    public ConcurrentQueue<string> Requests { get; } = new();
    public ConcurrentQueue<string> SessionIds { get; } = new();
    public ConcurrentQueue<string> AudioMessages { get; } = new();
    public ConcurrentQueue<string> SpectrumMessages { get; } = new();
    public int OpenSockets => Volatile.Read(ref _openSockets);

    public static async Task<MockUberSdr> StartAsync()
    {
        var mock = new MockUberSdr();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.UseWebSockets();
        app.MapPost("/connection", async (HttpContext http) =>
        {
            var body = await JsonDocument.ParseAsync(http.Request.Body);
            mock.SessionIds.Enqueue(body.RootElement.GetProperty("user_session_id").GetString()!);
            mock.Requests.Enqueue("POST /connection");
            http.Response.StatusCode = mock.ConnectionStatus;
            await http.Response.WriteAsJsonAsync(new { allowed = mock.ConnectionStatus == 200, reason = mock.ConnectionReason, session_timeout = 0, max_session_time = 0 });
        });
        app.Map("/ws", mock.AudioAsync);
        app.Map("/ws/user-spectrum", mock.SpectrumAsync);
        await app.StartAsync();
        mock._app = app;
        mock.Port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
        return mock;
    }

    private async Task AudioAsync(HttpContext http)
    {
        Requests.Enqueue("WS /ws" + http.Request.QueryString);
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        Interlocked.Increment(ref _openSockets);
        try
        {
            await SendTextAsync(socket, """{"type":"status","sessionId":"s","frequency":7074000,"mode":"usb","sampleRate":12000,"channels":1}""");
            await socket.SendAsync(Zstd(FullAudioPacket(12_000, 1, [1, -2])), WebSocketMessageType.Binary, true, default);
            await socket.SendAsync(Zstd(MinimalAudioPacket([3])), WebSocketMessageType.Binary, true, default);
            await ReceiveAllAsync(socket, AudioMessages);
        }
        finally
        {
            Interlocked.Decrement(ref _openSockets);
        }
    }

    private async Task SpectrumAsync(HttpContext http)
    {
        Requests.Enqueue("WS /ws/user-spectrum" + http.Request.QueryString);
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        Interlocked.Increment(ref _openSockets);
        try
        {
            await socket.SendAsync(Gzip("""{"type":"config","centerFreq":7100000,"binCount":4,"binBandwidth":100,"totalBandwidth":400}"""), WebSocketMessageType.Binary, true, default);
            await socket.SendAsync(SpecFull(7_100_000, [0f, 1f, 2f, 3f]), WebSocketMessageType.Binary, true, default);
            await socket.SendAsync(SpecDelta(7_100_000, (0, 9f)), WebSocketMessageType.Binary, true, default);
            await ReceiveAllAsync(socket, SpectrumMessages);
        }
        finally
        {
            Interlocked.Decrement(ref _openSockets);
        }
    }

    private static async Task ReceiveAllAsync(WebSocket socket, ConcurrentQueue<string> sink)
    {
        var buffer = new byte[8192];
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, default);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
                    return;
                }
                sink.Enqueue(Encoding.UTF8.GetString(buffer, 0, result.Count));
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException)
        {
        }
    }

    private static Task SendTextAsync(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, default);

    public static byte[] Zstd(byte[] data)
    {
        using var compressor = new ZstdSharp.Compressor();
        return compressor.Wrap(data).ToArray();
    }

    public static byte[] Gzip(string json)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(json));
        }
        return output.ToArray();
    }

    /// <summary>Version 3 full header (37 bytes, little-endian) followed by big-endian int16 samples.</summary>
    public static byte[] FullAudioPacket(int sampleRate, int channels, short[] samples)
    {
        var packet = new byte[37 + samples.Length * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, UberSdrAudioDecoder.FullMagic);
        packet[2] = 3;
        packet[3] = 2;
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(4), 123);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(12), 456);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(20), (uint)sampleRate);
        packet[24] = (byte)channels;
        BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(25), -60f);
        BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(29), -90f);
        WriteSamples(packet.AsSpan(37), samples);
        return packet;
    }

    public static byte[] MinimalAudioPacket(short[] samples)
    {
        var packet = new byte[13 + samples.Length * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(packet, UberSdrAudioDecoder.MinimalMagic);
        packet[2] = 3;
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(3), 789);
        WriteSamples(packet.AsSpan(13), samples);
        return packet;
    }

    private static void WriteSamples(Span<byte> target, short[] samples)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16BigEndian(target[(i * 2)..], samples[i]);
        }
    }

    public static byte[] SpecFull(ulong centerHz, float[] rawBins)
    {
        var packet = SpecHeader(UberSdrSpectrumDecoder.FlagFull, centerHz, rawBins.Length * 4);
        for (var i = 0; i < rawBins.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(22 + i * 4), rawBins[i]);
        }
        return packet;
    }

    public static byte[] SpecDelta(ulong centerHz, params (ushort Index, float Value)[] changes)
    {
        var packet = SpecHeader(UberSdrSpectrumDecoder.FlagDelta, centerHz, 2 + changes.Length * 6);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(22), (ushort)changes.Length);
        for (var i = 0; i < changes.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(24 + i * 6), changes[i].Index);
            BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(26 + i * 6), changes[i].Value);
        }
        return packet;
    }

    private static byte[] SpecHeader(byte flags, ulong centerHz, int bodyBytes)
    {
        var packet = new byte[22 + bodyBytes];
        "SPEC"u8.CopyTo(packet);
        packet[4] = 1;
        packet[5] = flags;
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(14), centerHz);
        return packet;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null)
        {
            return;
        }
        var app = _app;
        _app = null!;
        await app.StopAsync();
        await app.DisposeAsync();
    }
}

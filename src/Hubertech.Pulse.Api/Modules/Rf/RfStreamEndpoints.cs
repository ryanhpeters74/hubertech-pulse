using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hubertech.Pulse.Api.Endpoints;
using Hubertech.Pulse.Api.Infrastructure.Rf.Streaming;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Modules.Rf;

public sealed record StreamCapabilitiesDto(
    Guid ReceiverId, string Name, string Software, bool Supported, string? AdapterKey, IReadOnlyList<string> Modes, string? Reason,
    int MaxSessions, int ActiveSessions);

/// <summary>
/// Live spectrum and audio relay for RF Bench. Loopback callers only; the browser names an existing receiver row and
/// never a URL, so this is not an open proxy. Nothing is recorded, cached or written to disk.
/// <para>Browser protocol on <c>/api/rf/stream</c>: JSON text messages <c>open</c>, <c>status</c>, <c>audioFormat</c>
/// and <c>tuned</c>; binary messages tagged by their first byte:</para>
/// <list type="bullet">
/// <item><c>0x01</c> spectrum: byte 0 tag, bytes 1–3 zero, u32 bin count at 4, f64 center Hz at 8, f64 span Hz at 16,
/// then the bins as f32 dB in ascending frequency from byte 24 (all little-endian, 4-byte aligned).</item>
/// <item><c>0x02</c> audio: byte 0 tag, byte 1 zero, u16 channels at 2, u32 sample rate at 4, then s16le PCM from byte 8.</item>
/// </list>
/// The browser sends JSON <c>{type: setFrequency|setMode|setBandwidth|setAudioEnabled|keepalive, …}</c>.
/// </summary>
public static class RfStreamEndpoints
{
    public const string StreamRoute = "/api/rf/stream";
    public const byte SpectrumTag = 0x01;
    public const byte AudioTag = 0x02;
    public const int SpectrumHeaderBytes = 24;
    public const int AudioHeaderBytes = 8;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static IEndpointRouteBuilder MapRfStreamEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(StreamRoute + "/capabilities", GetCapabilities).WithTags("RfBench");
        app.MapGet(StreamRoute, StreamAsync).WithTags("RfBench").ExcludeFromDescription();
        return app;
    }

    private static async Task<IResult> GetCapabilities(Guid? receiverId, HttpContext http, PulseDbContext db,
        ReceiverStreamAdapterRegistry adapters, ReceiverStreamGate gate, IOptions<ReceiverStreamingOptions> options, CancellationToken ct)
    {
        if (!SystemEndpoints.IsLoopbackCaller(http.Connection.RemoteIpAddress))
        {
            return Forbidden();
        }
        if (receiverId is not { } id || id == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["receiverId"] = ["receiverId is required."] });
        }
        var node = await db.RfLiveReceivers.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id, ct);
        if (node is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Receiver not found");
        }
        var (adapter, reason) = Resolve(node, adapters, options.Value);
        return Results.Ok(new StreamCapabilitiesDto(node.Id, node.Name, node.Software, adapter is not null, adapter?.AdapterKey,
            adapter?.Modes ?? [], reason, gate.Capacity, gate.Active));
    }

    /// <summary>The adapter for a node, or null with the reason live tuning is unavailable.</summary>
    public static (IReceiverStreamAdapter? Adapter, string? Reason) Resolve(LiveReceiverNode node, ReceiverStreamAdapterRegistry adapters, ReceiverStreamingOptions options)
    {
        if (!options.Enabled)
        {
            return (null, "Live tuning is turned off (RfBench:Streaming:Enabled).");
        }
        if (!node.IsOnline)
        {
            return (null, "This receiver is offline.");
        }
        var adapter = adapters.Find(node);
        var software = string.IsNullOrWhiteSpace(node.Software) ? "this receiver software" : node.Software;
        return adapter is null
            ? (null, $"Live tuning is not available for {software}. Use Open Receiver to listen in its own page.")
            : (adapter, null);
    }

    private static async Task StreamAsync(HttpContext http, PulseDbContext db, ReceiverStreamAdapterRegistry adapters, ReceiverStreamGate gate,
        SafeUrlValidator validator, IOptions<ReceiverStreamingOptions> options, IHostApplicationLifetime lifetime, ILoggerFactory loggers)
    {
        var settings = options.Value;
        if (!SystemEndpoints.IsLoopbackCaller(http.Connection.RemoteIpAddress))
        {
            await Forbidden().ExecuteAsync(http);
            return;
        }
        if (!http.WebSockets.IsWebSocketRequest)
        {
            await Problem(StatusCodes.Status400BadRequest, "WebSocket required", "Connect to this endpoint with a WebSocket.").ExecuteAsync(http);
            return;
        }

        var query = http.Request.Query;
        if (!Guid.TryParse(query["receiverId"], out var receiverId)
            || !long.TryParse(query["freqHz"], out var freqHz) || freqHz is <= 0 or >= ReceiverRegistryParser.MaxFrequencyHz)
        {
            await Problem(StatusCodes.Status400BadRequest, "Invalid request", "receiverId and a positive freqHz are required.").ExecuteAsync(http);
            return;
        }
        var mode = string.IsNullOrWhiteSpace(query["mode"]) ? "usb" : query["mode"].ToString().Trim().ToLowerInvariant();
        var audio = !bool.TryParse(query["audio"], out var audioFlag) || audioFlag;

        var node = await db.RfLiveReceivers.AsNoTracking().FirstOrDefaultAsync(n => n.Id == receiverId, http.RequestAborted);
        if (node is null)
        {
            await Problem(StatusCodes.Status404NotFound, "Receiver not found", "No receiver with that id.").ExecuteAsync(http);
            return;
        }
        var (adapter, reason) = Resolve(node, adapters, settings);
        if (adapter is null)
        {
            await Problem(StatusCodes.Status409Conflict, "Live tuning unavailable", reason!).ExecuteAsync(http);
            return;
        }
        if (!adapter.Modes.Contains(mode))
        {
            await Problem(StatusCodes.Status400BadRequest, "Unsupported mode", $"Mode must be one of: {string.Join(", ", adapter.Modes)}.").ExecuteAsync(http);
            return;
        }

        // DNS-checked before any upstream socket is opened; the transport re-checks every connection at connect time.
        var target = UberSdrProtocol.BaseUri(node);
        var validation = await validator.ValidateAsync(target.AbsoluteUri, http.RequestAborted);
        if (!validation.IsAllowed)
        {
            await Problem(StatusCodes.Status400BadRequest, "Receiver address blocked", validation.Reason ?? "The receiver address is not public.").ExecuteAsync(http);
            return;
        }

        using var lease = gate.TryAcquire();
        if (lease is null)
        {
            await Problem(StatusCodes.Status429TooManyRequests, "Session limit reached",
                $"Only {gate.Capacity} live session(s) may run at once, so volunteer receivers are not hogged. Stop the other one first.").ExecuteAsync(http);
            return;
        }

        using var browser = await http.WebSockets.AcceptWebSocketAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, lifetime.ApplicationStopping);
        var relay = new Relay(browser, node, adapter, settings, loggers.CreateLogger("Hubertech.Pulse.RfStream"));
        await relay.RunAsync(new StreamRequest(freqHz, mode, audio), stop);
    }

    private static IResult Forbidden() => Problem(StatusCodes.Status403Forbidden, "Forbidden", "Live tuning is only available from this machine.");

    private static IResult Problem(int status, string title, string detail) => Results.Problem(statusCode: status, title: title, detail: detail);

    public static byte[] EncodeSpectrum(SpectrumFrameEvent frame)
    {
        var packet = new byte[SpectrumHeaderBytes + frame.Bins.Length * 4];
        packet[0] = SpectrumTag;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), (uint)frame.Bins.Length);
        BinaryPrimitives.WriteDoubleLittleEndian(packet.AsSpan(8), frame.CenterHz);
        BinaryPrimitives.WriteDoubleLittleEndian(packet.AsSpan(16), frame.SpanHz);
        for (var i = 0; i < frame.Bins.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(SpectrumHeaderBytes + i * 4), frame.Bins[i]);
        }
        return packet;
    }

    public static byte[] EncodeAudio(AudioChunkEvent chunk)
    {
        var packet = new byte[AudioHeaderBytes + chunk.Pcm.Length];
        packet[0] = AudioTag;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)chunk.Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), (uint)chunk.SampleRate);
        chunk.Pcm.CopyTo(packet, AudioHeaderBytes);
        return packet;
    }

    /// <summary>One browser ↔ upstream session. Every exit path disposes the upstream session, which frees the slot.</summary>
    private sealed class Relay(WebSocket browser, LiveReceiverNode node, IReceiverStreamAdapter adapter, ReceiverStreamingOptions settings, ILogger logger)
    {
        private readonly SemaphoreSlim _send = new(1, 1);
        private long _lastBrowserActivity = Environment.TickCount64;

        public async Task RunAsync(StreamRequest request, CancellationTokenSource stop)
        {
            var ct = stop.Token;
            await SendJsonAsync(new { type = "status", state = StreamState.Connecting, detail = $"Connecting to {node.Name}…", rxBytesPerSec = 0, software = node.Software }, ct);

            ReceiverStreamSession session;
            try
            {
                session = await adapter.ConnectAsync(node, request, ct);
            }
            catch (ReceiverStreamException ex)
            {
                await SendJsonAsync(new { type = "status", state = ex.State, detail = ex.Message, rxBytesPerSec = 0, software = node.Software }, ct);
                await CloseAsync(WebSocketCloseStatus.NormalClosure, ex.State.ToString());
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await using (session)
            {
                await SendJsonAsync(new
                {
                    type = "open",
                    receiverId = node.Id,
                    name = node.Name,
                    software = node.Software,
                    adapterKey = adapter.AdapterKey,
                    modes = adapter.Modes,
                    rangeStartHz = node.RangeStartHz,
                    rangeEndHz = node.RangeEndHz,
                }, ct);
                await SendJsonAsync(new { type = "status", state = StreamState.Connected, detail = (string?)null, rxBytesPerSec = 0, software = session.Software }, ct);

                var forward = ForwardEventsAsync(session, ct);
                var receive = ReceiveControlsAsync(session, ct);
                var tick = TickAsync(session, ct);
                await Task.WhenAny(forward, receive, tick);
                await stop.CancelAsync();
                try
                {
                    await Task.WhenAll(forward, receive, tick);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
                {
                }
            }
            await CloseAsync(WebSocketCloseStatus.NormalClosure, "stopped");
        }

        private async Task ForwardEventsAsync(ReceiverStreamSession session, CancellationToken ct)
        {
            StreamStatusEvent? last = null;
            await foreach (var e in session.Events.ReadAllAsync(ct))
            {
                switch (e)
                {
                    case SpectrumFrameEvent frame:
                        await SendBinaryAsync(EncodeSpectrum(frame), ct);
                        break;
                    case AudioChunkEvent chunk:
                        await SendBinaryAsync(EncodeAudio(chunk), ct);
                        break;
                    case AudioFormatEvent format:
                        await SendJsonAsync(new { type = "audioFormat", sampleRate = format.SampleRate, channels = format.Channels, encoding = "s16le" }, ct);
                        break;
                    case TunedEvent tuned:
                        await SendJsonAsync(new { type = "tuned", freqHz = tuned.FrequencyHz, mode = tuned.Mode, low = tuned.BandwidthLowHz, high = tuned.BandwidthHighHz }, ct);
                        break;
                    case StreamStatusEvent status:
                        last = status;
                        await SendJsonAsync(new { type = "status", state = status.State, detail = status.Detail, rxBytesPerSec = 0, software = session.Software }, ct);
                        break;
                }
            }
            if (last is null || last.State == StreamState.Connected)
            {
                await SendJsonAsync(new { type = "status", state = StreamState.Disconnected, detail = "The receiver ended the session.", rxBytesPerSec = 0, software = session.Software }, ct);
            }
        }

        private async Task ReceiveControlsAsync(ReceiverStreamSession session, CancellationToken ct)
        {
            var buffer = new byte[4096];
            while (!ct.IsCancellationRequested)
            {
                var result = await browser.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
                Interlocked.Exchange(ref _lastBrowserActivity, Environment.TickCount64);
                if (result.MessageType != WebSocketMessageType.Text || !result.EndOfMessage)
                {
                    continue; // Controls are small single-frame JSON; anything else is ignored.
                }
                StreamControl? control = null;
                try
                {
                    control = JsonSerializer.Deserialize<StreamControl>(buffer.AsSpan(0, result.Count), Json);
                }
                catch (JsonException)
                {
                }
                if (control is not null && control.Type != StreamControl.Keepalive)
                {
                    await session.SendControlAsync(control, ct);
                }
            }
        }

        private async Task TickAsync(ReceiverStreamSession session, CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var lastBytes = session.BytesReceived;
            var idleMs = settings.IdleTimeoutSeconds * 1000L;
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (Environment.TickCount64 - Interlocked.Read(ref _lastBrowserActivity) > idleMs)
                {
                    logger.LogInformation("Closing idle live session to {Receiver}", node.Name);
                    await SendJsonAsync(new { type = "status", state = StreamState.Disconnected, detail = "Closed after a period without activity, to free the receiver slot.", rxBytesPerSec = 0, software = session.Software }, ct);
                    return;
                }
                var bytes = session.BytesReceived;
                await SendJsonAsync(new { type = "status", state = StreamState.Connected, detail = (string?)null, rxBytesPerSec = bytes - lastBytes, software = session.Software }, ct);
                lastBytes = bytes;
            }
        }

        private Task SendJsonAsync(object message, CancellationToken ct) =>
            SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, Json), WebSocketMessageType.Text, ct);

        private Task SendBinaryAsync(byte[] packet, CancellationToken ct) => SendAsync(packet, WebSocketMessageType.Binary, ct);

        private async Task SendAsync(byte[] payload, WebSocketMessageType type, CancellationToken ct)
        {
            if (browser.State != WebSocketState.Open)
            {
                return;
            }
            await _send.WaitAsync(ct);
            try
            {
                await browser.SendAsync(payload, type, true, ct);
            }
            finally
            {
                _send.Release();
            }
        }

        private async Task CloseAsync(WebSocketCloseStatus status, string description)
        {
            try
            {
                if (browser.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await browser.CloseAsync(status, description, timeout.Token);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
            {
                browser.Abort();
            }
        }
    }
}

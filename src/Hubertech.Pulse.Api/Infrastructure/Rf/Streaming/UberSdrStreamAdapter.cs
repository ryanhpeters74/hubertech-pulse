using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Hubertech.Pulse.Api.Infrastructure.Security;
using Hubertech.Pulse.Api.Modules.Rf;
using Microsoft.Extensions.Options;

namespace Hubertech.Pulse.Api.Infrastructure.Rf.Streaming;

/// <summary>
/// Opens upstream connections for the relay. Production connections go through <see cref="SafeUrlValidator"/>'s
/// connect-time filter (no proxy, no redirects, public addresses only); tests substitute a transport that dials a
/// local mock receiver.
/// </summary>
public class ReceiverStreamTransport(SafeUrlValidator validator, IOptions<ReceiverStreamingOptions> options)
{
    public const string UserAgent = "HubertechPulse/1.0 (RF Bench live listener; one slot per session)";

    public virtual HttpMessageInvoker CreateInvoker() =>
        new(validator.CreateHandler(maxRedirects: 0, connectTimeout: TimeSpan.FromSeconds(options.Value.ConnectTimeoutSeconds)), disposeHandler: true);
}

/// <summary>
/// Streams spectrum and audio from an UberSDR receiver: one <c>POST /connection</c> check, then one audio socket
/// (<c>/ws</c>) and one spectrum socket (<c>/ws/user-spectrum</c>) under the same session id, so a listener holds
/// exactly one slot. See <see cref="UberSdrProtocol"/> for the wire format.
/// </summary>
public sealed class UberSdrStreamAdapter(ReceiverStreamTransport transport, IOptions<ReceiverStreamingOptions> options, ILogger<UberSdrStreamAdapter> logger)
    : IReceiverStreamAdapter
{
    public const string Key = "ubersdr";

    public string AdapterKey => Key;

    public IReadOnlyList<string> Modes => UberSdrProtocol.Modes;

    public static bool IsUberSdr(string? software) =>
        software is not null && software.Contains("ubersdr", StringComparison.OrdinalIgnoreCase);

    public bool CanHandle(LiveReceiverNode node) => node.IsOnline && IsUberSdr(node.Software);

    public async Task<ReceiverStreamSession> ConnectAsync(LiveReceiverNode node, StreamRequest request, CancellationToken ct)
    {
        if (!UberSdrProtocol.IsSupportedMode(request.Mode))
        {
            throw new ReceiverStreamException(StreamState.Unsupported, $"Mode '{request.Mode}' is not offered by UberSDR receivers.");
        }

        var baseUri = UberSdrProtocol.BaseUri(node);
        var sessionId = Guid.NewGuid().ToString();
        var (defaultLow, defaultHigh) = UberSdrProtocol.DefaultPassband(request.Mode);
        var low = request.BandwidthLowHz ?? defaultLow;
        var high = request.BandwidthHighHz ?? defaultHigh;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.ConnectTimeoutSeconds));
        var invoker = transport.CreateInvoker();
        ClientWebSocket? audio = null;
        ClientWebSocket? spectrum = null;
        try
        {
            baseUri = await CheckConnectionAsync(invoker, baseUri, sessionId, timeout.Token);
            audio = await OpenSocketAsync(invoker, UberSdrProtocol.AudioSocketUri(baseUri, sessionId, request.FrequencyHz, request.Mode, low, high), timeout.Token);
            spectrum = await OpenSocketAsync(invoker, UberSdrProtocol.SpectrumSocketUri(baseUri, sessionId, request.FrequencyHz, UberSdrProtocol.InitialBinBandwidthHz), timeout.Token);
            var session = new UberSdrStreamSession(node.Software, invoker, audio, spectrum, request, low, high, logger);
            session.Start();
            return session;
        }
        catch (Exception ex)
        {
            Abort(spectrum);
            Abort(audio);
            invoker.Dispose();
            if (ex is ReceiverStreamException)
            {
                throw;
            }
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new ReceiverStreamException(StreamState.Offline, $"The receiver did not answer within {options.Value.ConnectTimeoutSeconds} s.", ex);
            }
            if (ex is HttpRequestException http && http.Message.StartsWith("Outbound request blocked", StringComparison.Ordinal))
            {
                throw new ReceiverStreamException(StreamState.Refused, http.Message, ex);
            }
            if (ex is HttpRequestException or WebSocketException or IOException)
            {
                throw new ReceiverStreamException(StreamState.Offline, "The receiver could not be reached.", ex);
            }
            throw;
        }
    }

    /// <summary>Runs the connection check and returns the origin to stream from (https when the station upgrades to it).</summary>
    private static async Task<Uri> CheckConnectionAsync(HttpMessageInvoker invoker, Uri baseUri, string sessionId, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, UberSdrProtocol.ConnectionUri(baseUri))
            {
                Content = new StringContent(UberSdrProtocol.ConnectionRequestJson(sessionId), Encoding.UTF8, "application/json"),
            };
            request.Headers.UserAgent.ParseAdd(ReceiverStreamTransport.UserAgent);
            using var response = await invoker.SendAsync(request, ct);
            if (attempt == 0 && UberSdrProtocol.HttpsUpgrade(baseUri, (int)response.StatusCode, response.Headers.Location) is { } https)
            {
                baseUri = https;
                continue;
            }
            var body = await ReadBoundedAsync(response, ct);
            if (UberSdrProtocol.ReadConnectionAnswer((int)response.StatusCode, body) is { } refusal)
            {
                throw new ReceiverStreamException(refusal.State, refusal.Detail);
            }
            return baseUri;
        }
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[64 * 1024];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), ct)) > 0)
        {
            total += read;
        }
        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    private static async Task<ClientWebSocket> OpenSocketAsync(HttpMessageInvoker invoker, Uri uri, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("User-Agent", ReceiverStreamTransport.UserAgent);
        try
        {
            await socket.ConnectAsync(uri, invoker, ct);
            return socket;
        }
        catch (WebSocketException ex)
        {
            var status = (int)socket.HttpStatusCode;
            socket.Dispose();
            if (status == 0)
            {
                throw;
            }
            throw new ReceiverStreamException(UberSdrProtocol.UpgradeRefusalState(status), $"The receiver refused the stream (HTTP {status}).", ex);
        }
    }

    internal static void Abort(ClientWebSocket? socket)
    {
        if (socket is null)
        {
            return;
        }
        socket.Abort();
        socket.Dispose();
    }
}

internal sealed class UberSdrStreamSession : ReceiverStreamSession
{
    private static readonly TimeSpan KeepaliveInterval = TimeSpan.FromSeconds(30);
    private const int MaxMessageBytes = 2 * 1024 * 1024;

    private readonly HttpMessageInvoker _invoker;
    private readonly ClientWebSocket _audio;
    private readonly ClientWebSocket _spectrum;
    private readonly ILogger _logger;
    private readonly Channel<ReceiverStreamEvent> _events =
        Channel.CreateBounded<ReceiverStreamEvent>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _audioSend = new(1, 1);
    private readonly SemaphoreSlim _spectrumSend = new(1, 1);
    private readonly UberSdrAudioDecoder _audioDecoder = new();
    private readonly UberSdrSpectrumDecoder _spectrumDecoder = new();
    private readonly List<Task> _loops = [];
    private long _frequencyHz;
    private string _mode;
    private int _low;
    private int _high;
    private volatile bool _audioEnabled;
    private int _ended;
    private int _disposed;

    public UberSdrStreamSession(string software, HttpMessageInvoker invoker, ClientWebSocket audio, ClientWebSocket spectrum,
        StreamRequest request, int low, int high, ILogger logger) : base(software)
    {
        _invoker = invoker;
        _audio = audio;
        _spectrum = spectrum;
        _logger = logger;
        _frequencyHz = request.FrequencyHz;
        _mode = request.Mode;
        _low = low;
        _high = high;
        _audioEnabled = request.AudioEnabled;
    }

    public override ChannelReader<ReceiverStreamEvent> Events => _events.Reader;

    public void Start()
    {
        _events.Writer.TryWrite(new TunedEvent(_frequencyHz, _mode, _low, _high));
        var token = _stop.Token;
        _loops.Add(Task.Run(() => ReceiveLoopAsync(_audio, OnAudioMessage, token)));
        _loops.Add(Task.Run(() => ReceiveLoopAsync(_spectrum, OnSpectrumMessage, token)));
        _loops.Add(Task.Run(() => KeepaliveLoopAsync(token)));
    }

    public override async Task SendControlAsync(StreamControl control, CancellationToken ct)
    {
        switch (control.Type)
        {
            case StreamControl.SetFrequency when control.FrequencyHz is > 0 and < 10_000_000_000:
                _frequencyHz = control.FrequencyHz.Value;
                await TuneAsync(ct);
                await SendAsync(_spectrum, _spectrumSend, UberSdrProtocol.SpectrumPanJson(_frequencyHz), ct);
                break;
            case StreamControl.SetMode when UberSdrProtocol.IsSupportedMode(control.Mode):
                _mode = control.Mode!;
                (_low, _high) = UberSdrProtocol.DefaultPassband(_mode);
                await TuneAsync(ct);
                break;
            case StreamControl.SetBandwidth when control is { Low: { } low, High: { } high } && low < high && low >= -20_000 && high <= 20_000:
                (_low, _high) = (low, high);
                await TuneAsync(ct);
                break;
            case StreamControl.SetAudioEnabled when control.Enabled is { } enabled:
                _audioEnabled = enabled;
                break;
        }
    }

    private async Task TuneAsync(CancellationToken ct)
    {
        await SendAsync(_audio, _audioSend, UberSdrProtocol.TuneJson(_frequencyHz, _mode, _low, _high), ct);
        _events.Writer.TryWrite(new TunedEvent(_frequencyHz, _mode, _low, _high));
    }

    private async Task SendAsync(ClientWebSocket socket, SemaphoreSlim gate, string json, CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open)
        {
            return;
        }
        await gate.WaitAsync(ct);
        try
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            End(StreamState.Disconnected, "The receiver closed the connection.");
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task KeepaliveLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(KeepaliveInterval);
            while (await timer.WaitForNextTickAsync(ct))
            {
                await SendAsync(_audio, _audioSend, UberSdrProtocol.PingJson, ct);
                await SendAsync(_spectrum, _spectrumSend, UberSdrProtocol.PingJson, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, Action<WebSocketMessageType, ReadOnlyMemory<byte>> onMessage, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    var reason = string.IsNullOrWhiteSpace(socket.CloseStatusDescription) ? "The receiver ended the session." : socket.CloseStatusDescription;
                    End(StreamState.Disconnected, reason);
                    return;
                }
                CountBytes(result.Count);
                if (message.Length + result.Count > MaxMessageBytes)
                {
                    End(StreamState.Error, "The receiver sent an oversized message.");
                    return;
                }
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }
                try
                {
                    onMessage(result.MessageType, message.GetBuffer().AsMemory(0, (int)message.Length));
                }
                catch (Exception ex) when (ex is InvalidDataException or ZstdSharp.ZstdException or ArgumentException)
                {
                    _logger.LogDebug(ex, "Skipped an undecodable receiver message");
                }
                message.SetLength(0);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            End(StreamState.Disconnected, "The connection to the receiver was lost.");
        }
    }

    private void OnAudioMessage(WebSocketMessageType type, ReadOnlyMemory<byte> data)
    {
        if (type == WebSocketMessageType.Text)
        {
            HandleJson(UberSdrProtocol.ReadJsonMessage(data.Span));
            return;
        }
        if (_audioDecoder.Decode(data.Span) is not { } decoded)
        {
            return;
        }
        if (decoded.FormatChanged)
        {
            _events.Writer.TryWrite(new AudioFormatEvent(_audioDecoder.SampleRate, _audioDecoder.Channels));
        }
        if (_audioEnabled && decoded.Pcm.Length > 0)
        {
            _events.Writer.TryWrite(new AudioChunkEvent(_audioDecoder.SampleRate, _audioDecoder.Channels, decoded.Pcm));
        }
    }

    private void OnSpectrumMessage(WebSocketMessageType type, ReadOnlyMemory<byte> data)
    {
        if (type == WebSocketMessageType.Binary && UberSdrProtocol.IsGzip(data.Span))
        {
            var json = UberSdrProtocol.ReadJsonMessage(UberSdrProtocol.Gunzip(data.Span));
            if (json is { Type: "config" } config)
            {
                _spectrumDecoder.ApplyConfig(config.Root);
                return;
            }
            HandleJson(json);
            return;
        }
        if (type == WebSocketMessageType.Text)
        {
            HandleJson(UberSdrProtocol.ReadJsonMessage(data.Span));
            return;
        }
        if (_spectrumDecoder.Decode(data.Span) is { } frame)
        {
            _events.Writer.TryWrite(frame);
        }
    }

    private void HandleJson((string Type, string? Error, int Status, System.Text.Json.JsonElement Root)? message)
    {
        if (message is not { Type: "error" } error)
        {
            return;
        }
        var state = error.Status switch
        {
            429 => StreamState.RateLimited,
            503 => StreamState.SlotFull,
            401 or 403 => StreamState.Refused,
            _ => StreamState.Error,
        };
        // Errors on the open socket (a rejected tune, a rate-limited command) are reported, not fatal.
        _events.Writer.TryWrite(new StreamStatusEvent(state, error.Error ?? "The receiver reported an error."));
    }

    private void End(StreamState state, string detail)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
        {
            return;
        }
        _events.Writer.TryWrite(new StreamStatusEvent(state, detail));
        _events.Writer.TryComplete();
        _stop.Cancel();
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        Interlocked.Exchange(ref _ended, 1);
        _events.Writer.TryComplete();
        await _stop.CancelAsync();
        await CloseQuietlyAsync(_audio);
        await CloseQuietlyAsync(_spectrum);
        try
        {
            await Task.WhenAll(_loops).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // Loops end on their own once the sockets are aborted.
        }
        _invoker.Dispose();
        _stop.Dispose();
    }

    private static async Task CloseQuietlyAsync(ClientWebSocket socket)
    {
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "listener left", close.Token);
            }
        }
        catch (Exception)
        {
            // Closing is best effort; Abort below releases the slot regardless.
        }
        UberSdrStreamAdapter.Abort(socket);
    }
}

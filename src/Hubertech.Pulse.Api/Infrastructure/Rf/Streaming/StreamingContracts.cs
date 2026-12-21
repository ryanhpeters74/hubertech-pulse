using System.Threading.Channels;
using Hubertech.Pulse.Api.Modules.Rf;

namespace Hubertech.Pulse.Api.Infrastructure.Rf.Streaming;

/// <summary>
/// One receiver software stack that RF Bench can stream from. Implementations are registered in DI and found through
/// <see cref="ReceiverStreamAdapterRegistry"/>, so a new stack (rtl_tcp, KiwiSDR, OpenWebRX…) plugs in without
/// touching the relay endpoint or the Angular client.
/// </summary>
public interface IReceiverStreamAdapter
{
    string AdapterKey { get; }

    /// <summary>Demodulation modes this adapter can request, in display order.</summary>
    IReadOnlyList<string> Modes { get; }

    bool CanHandle(LiveReceiverNode node);

    /// <summary>
    /// Opens the upstream session. Throws <see cref="ReceiverStreamException"/> with an explicit state when the
    /// receiver refuses (slot full, password, ban, rate limit) or cannot be reached.
    /// </summary>
    Task<ReceiverStreamSession> ConnectAsync(LiveReceiverNode node, StreamRequest request, CancellationToken ct);
}

public sealed record StreamRequest(long FrequencyHz, string Mode, bool AudioEnabled, int? BandwidthLowHz = null, int? BandwidthHighHz = null);

/// <summary>Connection states reported to the browser (serialized in camelCase).</summary>
public enum StreamState
{
    Connecting,
    Connected,
    SlotFull,
    AuthRequired,
    RateLimited,
    Refused,
    Offline,
    Unsupported,
    Error,
    Disconnected,
}

public sealed class ReceiverStreamException(StreamState state, string detail, Exception? inner = null)
    : Exception(detail, inner)
{
    public StreamState State { get; } = state;
}

/// <summary>Everything an upstream session pushes, already normalized for the browser.</summary>
public abstract record ReceiverStreamEvent;

/// <summary>Power per bin in dB, ascending frequency; <see cref="SpanHz"/> is 0 until the receiver reported its bin width.</summary>
public sealed record SpectrumFrameEvent(double CenterHz, double SpanHz, float[] Bins) : ReceiverStreamEvent;

/// <summary>Announced before the first audio chunk and whenever the format changes.</summary>
public sealed record AudioFormatEvent(int SampleRate, int Channels) : ReceiverStreamEvent;

/// <summary>Signed 16-bit little-endian PCM, interleaved when stereo.</summary>
public sealed record AudioChunkEvent(int SampleRate, int Channels, byte[] Pcm) : ReceiverStreamEvent;

public sealed record StreamStatusEvent(StreamState State, string? Detail) : ReceiverStreamEvent;

/// <summary>What the receiver says it is now tuned to, after a control message took effect.</summary>
public sealed record TunedEvent(long FrequencyHz, string Mode, int BandwidthLowHz, int BandwidthHighHz) : ReceiverStreamEvent;

/// <summary>A browser command. Only the fields its <see cref="Type"/> needs are read.</summary>
public sealed record StreamControl(string Type, long? FrequencyHz = null, string? Mode = null, int? Low = null, int? High = null, bool? Enabled = null)
{
    public const string SetFrequency = "setFrequency";
    public const string SetMode = "setMode";
    public const string SetBandwidth = "setBandwidth";
    public const string SetAudioEnabled = "setAudioEnabled";
    public const string Keepalive = "keepalive";
}

/// <summary>
/// A live upstream session. Events are read from <see cref="Events"/>; the channel completes when the upstream ends.
/// Disposing tears down every upstream socket immediately.
/// </summary>
public abstract class ReceiverStreamSession : IAsyncDisposable
{
    private long _bytesReceived;

    protected ReceiverStreamSession(string software) => Software = software;

    public string Software { get; }

    public abstract ChannelReader<ReceiverStreamEvent> Events { get; }

    /// <summary>Upstream bytes received so far (for the kB/s readout).</summary>
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    protected void CountBytes(int count) => Interlocked.Add(ref _bytesReceived, count);

    public abstract Task SendControlAsync(StreamControl control, CancellationToken ct);

    public abstract ValueTask DisposeAsync();
}

public sealed class ReceiverStreamAdapterRegistry(IEnumerable<IReceiverStreamAdapter> adapters)
{
    private readonly IReadOnlyList<IReceiverStreamAdapter> _adapters = adapters.ToList();

    public IReceiverStreamAdapter? Find(LiveReceiverNode node) => _adapters.FirstOrDefault(a => a.CanHandle(node));
}

/// <summary>Bound from <c>RfBench:Streaming</c>.</summary>
public sealed class ReceiverStreamingOptions
{
    public const string SectionName = "RfBench:Streaming";

    /// <summary>Never more than this many volunteer slots at once, whatever the configuration says.</summary>
    public const int HardMaxSessions = 2;

    public bool Enabled { get; set; } = true;
    public int MaxConcurrentSessions { get; set; } = 1;
    public int IdleTimeoutSeconds { get; set; } = 300;
    public int ConnectTimeoutSeconds { get; set; } = 10;

    public void Normalize()
    {
        MaxConcurrentSessions = Math.Clamp(MaxConcurrentSessions, 1, HardMaxSessions);
        IdleTimeoutSeconds = Math.Clamp(IdleTimeoutSeconds, 10, 3600);
        ConnectTimeoutSeconds = Math.Clamp(ConnectTimeoutSeconds, 2, 60);
    }
}

/// <summary>Caps concurrent relay sessions; acquiring never waits.</summary>
public sealed class ReceiverStreamGate
{
    private readonly SemaphoreSlim _slots;
    private int _active;

    public ReceiverStreamGate(Microsoft.Extensions.Options.IOptions<ReceiverStreamingOptions> options)
    {
        Capacity = options.Value.MaxConcurrentSessions;
        _slots = new SemaphoreSlim(Capacity, Capacity);
    }

    public int Capacity { get; }

    public int Active => Volatile.Read(ref _active);

    public IDisposable? TryAcquire()
    {
        if (!_slots.Wait(0))
        {
            return null;
        }
        Interlocked.Increment(ref _active);
        return new Lease(this);
    }

    private sealed class Lease(ReceiverStreamGate gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Interlocked.Decrement(ref gate._active);
                gate._slots.Release();
            }
        }
    }
}

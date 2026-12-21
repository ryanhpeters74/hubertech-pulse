namespace Hubertech.Pulse.Api.Infrastructure.Discovery;

/// <summary>
/// Bound from the <c>AutoDiscovery</c> section. <see cref="Enabled"/> is the global kill switch for every
/// automatic background network pass (Autodesk catch-up sync, scheduled recipe crawls, feed recovery).
/// Manual actions started from the UI or API still run when it is off.
/// </summary>
public sealed class AutoDiscoveryOptions
{
    public const string SectionName = "AutoDiscovery";

    /// <summary>Off = no automatic outbound traffic at startup or on timers. Default on.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Delay before the first background pass, so startup and the first page load stay fast.</summary>
    public int StartupDelaySeconds { get; set; } = 2;

    /// <summary>An active source whose newest item is older than this is marked <see cref="SourceLifecycleState.Stale"/>.</summary>
    public int DormancyDays { get; set; } = 180;

    /// <summary>Per-request timeout for <see cref="ResilientHttpFetcher"/>.</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;

    /// <summary>Largest response body (after decompression) <see cref="ResilientHttpFetcher"/> accepts.</summary>
    public long MaxResponseBytes { get; set; } = 5 * 1024 * 1024;

    public string UserAgent { get; set; } = "HubertechPulse/1.0 (local feed reader; self-hosted, single user)";

    public TimeSpan StartupDelay => TimeSpan.FromSeconds(Math.Max(0, StartupDelaySeconds));
    public TimeSpan Dormancy => TimeSpan.FromDays(Math.Max(1, DormancyDays));
    public TimeSpan RequestTimeout => TimeSpan.FromSeconds(Math.Clamp(RequestTimeoutSeconds, 1, 300));
}

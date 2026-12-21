namespace Hubertech.Pulse.Api.Infrastructure.Discovery;

/// <summary>Where a source is in its automatic lifecycle. Stored as text.</summary>
public enum SourceLifecycleState
{
    /// <summary>Found automatically, not yet proven by a successful sync.</summary>
    Candidate,
    /// <summary>Syncing normally.</summary>
    Active,
    /// <summary>Repeated failures, or no new items for longer than the dormancy threshold. Still retried.</summary>
    Stale,
    /// <summary>Persistent failures or low-quality / drifted content. Retried only on the backoff schedule.</summary>
    Quarantined,
    /// <summary>Gave up automatically. Never synced in the background; a manual sync can revive it.</summary>
    Retired,
}

/// <summary>How a source entered the database. Stored as text.</summary>
public enum DiscoveryChannel
{
    Seed,
    GitHubSearch,
    StackExchange,
    Marginalia,
    LinkCrawl,
    Blogroll,
    Registry,
    Manual,
    OpmlImport,
}

/// <summary>
/// The health fields every automatically maintained source carries. <see cref="BackoffPolicy"/> works on
/// this contract only, so any module's source entity can opt in by implementing it.
/// </summary>
public interface ISourceHealthState
{
    SourceLifecycleState State { get; set; }
    int ConsecutiveFailures { get; set; }
    DateTimeOffset? NextRetryUtc { get; set; }
    DateTimeOffset? LastSuccessUtc { get; set; }
    DateTimeOffset? LastPublishedUtc { get; set; }
    int? LastHttpStatus { get; set; }
    string? LastError { get; set; }

    /// <summary>0–1; null until content has been scored.</summary>
    double? QualityScore { get; set; }

    /// <summary>Set by the user. Pinned sources are never quarantined or retired automatically.</summary>
    bool UserPinned { get; set; }

    DiscoveryChannel DiscoveredVia { get; set; }

    /// <summary>When <see cref="State"/> last changed; drives Quarantined → Retired.</summary>
    DateTimeOffset? StateChangedUtc { get; set; }
}

/// <summary>Stand-alone implementation of <see cref="ISourceHealthState"/> (tests, in-memory candidates).</summary>
public sealed class SourceHealthState : ISourceHealthState
{
    public SourceLifecycleState State { get; set; } = SourceLifecycleState.Active;
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? NextRetryUtc { get; set; }
    public DateTimeOffset? LastSuccessUtc { get; set; }
    public DateTimeOffset? LastPublishedUtc { get; set; }
    public int? LastHttpStatus { get; set; }
    public string? LastError { get; set; }
    public double? QualityScore { get; set; }
    public bool UserPinned { get; set; }
    public DiscoveryChannel DiscoveredVia { get; set; } = DiscoveryChannel.Manual;
    public DateTimeOffset? StateChangedUtc { get; set; }
}

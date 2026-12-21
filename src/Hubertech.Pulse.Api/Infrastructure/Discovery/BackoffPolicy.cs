namespace Hubertech.Pulse.Api.Infrastructure.Discovery;

/// <summary>
/// Deterministic retry schedule and lifecycle transitions for <see cref="ISourceHealthState"/>.
/// Each call makes at most one state transition, so a source always walks
/// Active → Stale → Quarantined → Retired one step at a time.
/// <list type="bullet">
/// <item>Failure n waits 15 m, 1 h, 4 h, 12 h, 24 h, 72 h, then 7 days for every later failure.</item>
/// <item>Active → Stale after <see cref="StaleAfterFailures"/> consecutive failures. An unproven Candidate that fails
/// that often is Retired instead (pinned candidates go Stale).</item>
/// <item>Stale → Quarantined on a content drift / quality failure, or after <see cref="QuarantineAfterFailures"/>
/// consecutive failures. Never for pinned sources.</item>
/// <item>Quarantined → Retired after <see cref="RetireAfter"/> without recovery. Never for pinned sources.</item>
/// <item>A successful sync clears the failure count and retry time and restores Active, unless the content
/// scored below <see cref="LowQualityThreshold"/>.</item>
/// </list>
/// </summary>
public static class BackoffPolicy
{
    public const int StaleAfterFailures = 3;
    public const int QuarantineAfterFailures = 8;
    public const double LowQualityThreshold = 0.25;

    public static readonly TimeSpan RetireAfter = TimeSpan.FromDays(14);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromDays(7);

    private static readonly TimeSpan[] Schedule =
    [
        TimeSpan.FromMinutes(15),
        TimeSpan.FromHours(1),
        TimeSpan.FromHours(4),
        TimeSpan.FromHours(12),
        TimeSpan.FromHours(24),
        TimeSpan.FromHours(72),
    ];

    /// <summary>Wait after the given number of consecutive failures (0 → no wait).</summary>
    public static TimeSpan DelayFor(int consecutiveFailures) => consecutiveFailures switch
    {
        <= 0 => TimeSpan.Zero,
        _ when consecutiveFailures <= Schedule.Length => Schedule[consecutiveFailures - 1],
        _ => MaxDelay,
    };

    /// <summary>True when background work may fetch the source now. Retired sources never are.</summary>
    public static bool IsDue(ISourceHealthState source, DateTimeOffset now) =>
        source.State != SourceLifecycleState.Retired && (source.NextRetryUtc is null || source.NextRetryUtc <= now);

    /// <summary>
    /// Records a failed fetch. <paramref name="contentDrift"/> marks a response that arrived but is no longer
    /// valid content (e.g. a feed URL now serving an HTML page); it counts as a quality failure.
    /// </summary>
    public static void RecordFailure(
        ISourceHealthState source, DateTimeOffset now, int? httpStatus, string error, bool contentDrift = false)
    {
        source.ConsecutiveFailures++;
        source.NextRetryUtc = now + DelayFor(source.ConsecutiveFailures);
        source.LastHttpStatus = httpStatus;
        source.LastError = error;

        var next = source.State switch
        {
            SourceLifecycleState.Candidate
                when contentDrift || source.ConsecutiveFailures >= StaleAfterFailures
                => source.UserPinned ? SourceLifecycleState.Stale : SourceLifecycleState.Retired,
            SourceLifecycleState.Active
                when contentDrift || source.ConsecutiveFailures >= StaleAfterFailures => SourceLifecycleState.Stale,
            SourceLifecycleState.Stale
                when !source.UserPinned && (contentDrift || source.ConsecutiveFailures >= QuarantineAfterFailures)
                => SourceLifecycleState.Quarantined,
            var unchanged => unchanged,
        };
        SetState(source, next, now);
    }

    /// <summary>
    /// Records a successful fetch. <paramref name="latestPublishedUtc"/> is the newest item date seen;
    /// <paramref name="qualityScore"/> is null when there was nothing to score (e.g. 304 Not Modified).
    /// With <paramref name="enforceQuality"/> false the score is stored but never changes the state (curated sources).
    /// </summary>
    public static void RecordSuccess(
        ISourceHealthState source, DateTimeOffset now, DateTimeOffset? latestPublishedUtc = null,
        double? qualityScore = null, int? httpStatus = 200, bool enforceQuality = true)
    {
        source.ConsecutiveFailures = 0;
        source.NextRetryUtc = null;
        source.LastSuccessUtc = now;
        source.LastHttpStatus = httpStatus;
        source.LastError = null;
        if (latestPublishedUtc is { } published && (source.LastPublishedUtc is null || published > source.LastPublishedUtc))
        {
            source.LastPublishedUtc = published;
        }
        if (qualityScore is { } score)
        {
            source.QualityScore = Math.Clamp(score, 0, 1);
        }

        var lowQuality = enforceQuality && source.QualityScore < LowQualityThreshold;
        var next = !lowQuality ? SourceLifecycleState.Active
            : source.UserPinned ? SourceLifecycleState.Stale
            : source.State switch
            {
                SourceLifecycleState.Stale or SourceLifecycleState.Quarantined => SourceLifecycleState.Quarantined,
                _ => SourceLifecycleState.Stale,
            };
        SetState(source, next, now);
    }

    /// <summary>Active sources with nothing new for longer than <paramref name="dormancy"/> become Stale.</summary>
    public static bool ApplyDormancy(ISourceHealthState source, DateTimeOffset now, TimeSpan dormancy)
    {
        if (source.State != SourceLifecycleState.Active || source.LastPublishedUtc is not { } published || published > now - dormancy)
        {
            return false;
        }
        SetState(source, SourceLifecycleState.Stale, now);
        return true;
    }

    /// <summary>Quarantined, unpinned sources that have not recovered within <see cref="RetireAfter"/> are retired.</summary>
    public static bool ApplyRetirement(ISourceHealthState source, DateTimeOffset now)
    {
        if (source.State != SourceLifecycleState.Quarantined || source.UserPinned
            || (source.StateChangedUtc ?? now) > now - RetireAfter)
        {
            return false;
        }
        SetState(source, SourceLifecycleState.Retired, now);
        source.NextRetryUtc = null;
        return true;
    }

    private static void SetState(ISourceHealthState source, SourceLifecycleState next, DateTimeOffset now)
    {
        if (source.State != next || source.StateChangedUtc is null)
        {
            source.State = next;
            source.StateChangedUtc = now;
        }
    }
}

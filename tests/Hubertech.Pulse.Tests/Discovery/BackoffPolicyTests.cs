using Hubertech.Pulse.Api.Infrastructure.Discovery;

namespace Hubertech.Pulse.Tests.Discovery;

public class BackoffPolicyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static void Fail(ISourceHealthState s, int times, DateTimeOffset? now = null)
    {
        for (var i = 0; i < times; i++)
        {
            BackoffPolicy.RecordFailure(s, now ?? T0, 503, "HTTP 503 Service Unavailable");
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 15)]
    [InlineData(2, 60)]
    [InlineData(3, 240)]
    [InlineData(4, 720)]
    [InlineData(5, 1440)]
    [InlineData(6, 4320)]
    [InlineData(7, 10080)]
    [InlineData(50, 10080)]
    public void Delays_grow_exponentially_and_cap_at_seven_days(int failures, int minutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(minutes), BackoffPolicy.DelayFor(failures));
    }

    [Fact]
    public void Failures_schedule_the_next_retry_and_record_the_error()
    {
        var s = new SourceHealthState();

        BackoffPolicy.RecordFailure(s, T0, 500, "HTTP 500");

        Assert.Equal(1, s.ConsecutiveFailures);
        Assert.Equal(T0.AddMinutes(15), s.NextRetryUtc);
        Assert.Equal(500, s.LastHttpStatus);
        Assert.Equal("HTTP 500", s.LastError);
        Assert.False(BackoffPolicy.IsDue(s, T0.AddMinutes(14)));
        Assert.True(BackoffPolicy.IsDue(s, T0.AddMinutes(15)));
    }

    [Fact]
    public void Full_lifecycle_active_stale_quarantined_retired()
    {
        var s = new SourceHealthState { State = SourceLifecycleState.Active };

        Fail(s, 2);
        Assert.Equal(SourceLifecycleState.Active, s.State);

        Fail(s, 1);
        Assert.Equal(SourceLifecycleState.Stale, s.State);
        Assert.Equal(3, s.ConsecutiveFailures);

        Fail(s, 4);
        Assert.Equal(SourceLifecycleState.Stale, s.State);

        Fail(s, 1, T0.AddHours(1));
        Assert.Equal(SourceLifecycleState.Quarantined, s.State);
        Assert.Equal(8, s.ConsecutiveFailures);
        Assert.Equal(T0.AddHours(1), s.StateChangedUtc);

        Assert.False(BackoffPolicy.ApplyRetirement(s, T0.AddHours(1).AddDays(13)));
        Assert.Equal(SourceLifecycleState.Quarantined, s.State);

        Assert.True(BackoffPolicy.ApplyRetirement(s, T0.AddHours(1).AddDays(14)));
        Assert.Equal(SourceLifecycleState.Retired, s.State);
        Assert.False(BackoffPolicy.IsDue(s, T0.AddYears(1)));
    }

    [Fact]
    public void Content_drift_quarantines_a_stale_source_immediately()
    {
        var s = new SourceHealthState();
        Fail(s, 3);
        Assert.Equal(SourceLifecycleState.Stale, s.State);

        BackoffPolicy.RecordFailure(s, T0, 200, "Unsupported feed format", contentDrift: true);

        Assert.Equal(SourceLifecycleState.Quarantined, s.State);
    }

    [Fact]
    public void Content_drift_moves_an_active_source_only_one_step()
    {
        var s = new SourceHealthState();

        BackoffPolicy.RecordFailure(s, T0, 200, "Unsupported feed format", contentDrift: true);

        Assert.Equal(SourceLifecycleState.Stale, s.State);
    }

    [Theory]
    [InlineData(SourceLifecycleState.Stale)]
    [InlineData(SourceLifecycleState.Quarantined)]
    [InlineData(SourceLifecycleState.Retired)]
    [InlineData(SourceLifecycleState.Candidate)]
    public void A_successful_sync_resets_backoff_and_restores_active(SourceLifecycleState from)
    {
        var s = new SourceHealthState { State = from, ConsecutiveFailures = 9, NextRetryUtc = T0.AddDays(7), LastError = "x", LastHttpStatus = 500 };

        BackoffPolicy.RecordSuccess(s, T0, latestPublishedUtc: T0.AddDays(-1), qualityScore: 0.9);

        Assert.Equal(SourceLifecycleState.Active, s.State);
        Assert.Equal(0, s.ConsecutiveFailures);
        Assert.Null(s.NextRetryUtc);
        Assert.Null(s.LastError);
        Assert.Equal(200, s.LastHttpStatus);
        Assert.Equal(T0, s.LastSuccessUtc);
        Assert.Equal(T0.AddDays(-1), s.LastPublishedUtc);
        Assert.Equal(0.9, s.QualityScore);
    }

    [Fact]
    public void A_not_modified_success_keeps_the_previous_quality_score_and_publish_date()
    {
        var s = new SourceHealthState { QualityScore = 0.8, LastPublishedUtc = T0.AddDays(-2), ConsecutiveFailures = 2 };

        BackoffPolicy.RecordSuccess(s, T0, latestPublishedUtc: null, qualityScore: null, httpStatus: 304);

        Assert.Equal(0.8, s.QualityScore);
        Assert.Equal(T0.AddDays(-2), s.LastPublishedUtc);
        Assert.Equal(304, s.LastHttpStatus);
        Assert.Equal(SourceLifecycleState.Active, s.State);
    }

    [Fact]
    public void Low_quality_content_keeps_a_quarantined_source_quarantined()
    {
        var s = new SourceHealthState { State = SourceLifecycleState.Quarantined, StateChangedUtc = T0.AddDays(-3) };

        BackoffPolicy.RecordSuccess(s, T0, qualityScore: 0.1);

        Assert.Equal(SourceLifecycleState.Quarantined, s.State);
        Assert.Equal(T0.AddDays(-3), s.StateChangedUtc); // The retirement clock keeps running.
        Assert.Equal(0, s.ConsecutiveFailures);
    }

    [Fact]
    public void Low_quality_content_walks_active_to_stale_then_quarantined()
    {
        var s = new SourceHealthState();

        BackoffPolicy.RecordSuccess(s, T0, qualityScore: 0.1);
        Assert.Equal(SourceLifecycleState.Stale, s.State);

        BackoffPolicy.RecordSuccess(s, T0, qualityScore: 0.1);
        Assert.Equal(SourceLifecycleState.Quarantined, s.State);
    }

    [Fact]
    public void Pinned_sources_go_stale_but_are_never_quarantined_or_retired()
    {
        var s = new SourceHealthState { UserPinned = true };

        Fail(s, 30);
        Assert.Equal(SourceLifecycleState.Stale, s.State);

        BackoffPolicy.RecordFailure(s, T0, 200, "drift", contentDrift: true);
        Assert.Equal(SourceLifecycleState.Stale, s.State);

        BackoffPolicy.RecordSuccess(s, T0, qualityScore: 0.05);
        Assert.Equal(SourceLifecycleState.Stale, s.State);

        // Even a pinned source that was quarantined before it was pinned is never retired.
        s.State = SourceLifecycleState.Quarantined;
        s.StateChangedUtc = T0.AddDays(-60);
        Assert.False(BackoffPolicy.ApplyRetirement(s, T0));
        Assert.Equal(SourceLifecycleState.Quarantined, s.State);

        BackoffPolicy.RecordSuccess(s, T0, qualityScore: 1);
        Assert.Equal(SourceLifecycleState.Active, s.State);
    }

    [Fact]
    public void Dormant_active_sources_become_stale()
    {
        var dormancy = TimeSpan.FromDays(180);
        var fresh = new SourceHealthState { LastPublishedUtc = T0.AddDays(-30) };
        var dormant = new SourceHealthState { LastPublishedUtc = T0.AddDays(-181) };
        var undated = new SourceHealthState();

        Assert.False(BackoffPolicy.ApplyDormancy(fresh, T0, dormancy));
        Assert.True(BackoffPolicy.ApplyDormancy(dormant, T0, dormancy));
        Assert.False(BackoffPolicy.ApplyDormancy(undated, T0, dormancy));

        Assert.Equal(SourceLifecycleState.Active, fresh.State);
        Assert.Equal(SourceLifecycleState.Stale, dormant.State);
    }

    [Fact]
    public void Transitions_are_deterministic()
    {
        static string Run()
        {
            var s = new SourceHealthState();
            var log = new List<string>();
            for (var i = 0; i < 10; i++)
            {
                BackoffPolicy.RecordFailure(s, T0.AddHours(i), 500, "e");
                log.Add($"{s.State}:{s.ConsecutiveFailures}:{s.NextRetryUtc:O}");
            }
            return string.Join('|', log);
        }

        Assert.Equal(Run(), Run());
    }
}

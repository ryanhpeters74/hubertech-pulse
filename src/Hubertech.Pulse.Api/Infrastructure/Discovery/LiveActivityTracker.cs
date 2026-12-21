namespace Hubertech.Pulse.Api.Infrastructure.Discovery;

public sealed record ModuleActivityDto(
    string ModuleKey,
    bool IsRunning,
    string Phase,
    int Discovered,
    int Added,
    int Healed,
    int Quarantined,
    string? LastMessage,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? FinishedUtc);

public sealed record ActivitySnapshotDto(bool AutoDiscoveryEnabled, IReadOnlyList<ModuleActivityDto> Modules, DateTimeOffset UpdatedUtc);

/// <summary>
/// In-memory, thread-safe record of what each module's background work is doing right now, for
/// <c>GET /api/system/activity</c>. Nothing is persisted: after a restart every module is simply unknown
/// until it reports again. Counters: discovered = candidate sources found, added = new items or sources
/// stored, healed = source URLs rewritten after a redirect or relocation, quarantined = sources quarantined
/// or retired.
/// </summary>
public sealed class LiveActivityTracker(TimeProvider timeProvider)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ModuleActivityDto> _modules = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? _updatedUtc;

    /// <summary>Marks a run as started and resets its counters.</summary>
    public void Begin(string moduleKey, string phase, string? message = null)
    {
        lock (_gate)
        {
            var now = Touch();
            _modules[moduleKey] = new ModuleActivityDto(moduleKey, true, phase, 0, 0, 0, 0, message, now, null);
        }
    }

    /// <summary>Updates the phase/message of a run and adds to its counters.</summary>
    public void Report(
        string moduleKey, string? phase = null, string? message = null,
        int discovered = 0, int added = 0, int healed = 0, int quarantined = 0)
    {
        lock (_gate)
        {
            var now = Touch();
            var current = _modules.GetValueOrDefault(moduleKey)
                ?? new ModuleActivityDto(moduleKey, true, phase ?? "Running", 0, 0, 0, 0, null, now, null);
            _modules[moduleKey] = current with
            {
                Phase = phase ?? current.Phase,
                LastMessage = message ?? current.LastMessage,
                Discovered = current.Discovered + discovered,
                Added = current.Added + added,
                Healed = current.Healed + healed,
                Quarantined = current.Quarantined + quarantined,
            };
        }
    }

    /// <summary>Marks a run as finished; counters are kept until the next <see cref="Begin"/>.</summary>
    public void Complete(string moduleKey, string message, string phase = "Idle")
    {
        lock (_gate)
        {
            var now = Touch();
            var current = _modules.GetValueOrDefault(moduleKey)
                ?? new ModuleActivityDto(moduleKey, false, phase, 0, 0, 0, 0, null, null, null);
            _modules[moduleKey] = current with { IsRunning = false, Phase = phase, LastMessage = message, FinishedUtc = now };
        }
    }

    public ActivitySnapshotDto Snapshot(bool autoDiscoveryEnabled)
    {
        lock (_gate)
        {
            return new ActivitySnapshotDto(
                autoDiscoveryEnabled,
                _modules.Values.OrderBy(m => m.ModuleKey, StringComparer.Ordinal).ToList(),
                _updatedUtc ?? timeProvider.GetUtcNow());
        }
    }

    private DateTimeOffset Touch() => (_updatedUtc = timeProvider.GetUtcNow()).Value;
}

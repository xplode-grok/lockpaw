namespace Lockpaw;

public static class PingTiming
{
    public static readonly TimeSpan BareDebounce = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan RelayWindow = TimeSpan.FromSeconds(30);
    public const int PulseCount = 2;
    public static readonly TimeSpan PulsePeriod = TimeSpan.FromSeconds(2.2);
}

public readonly record struct PingDecision(bool ShouldPulse, bool ShouldNotify, bool WithSound)
{
    public static PingDecision None => new(false, false, false);

    /// A ping only matters while the screen is covered. Unlocked, the agent's own UI is already visible.
    public static PingDecision Make(LockState state, bool soundEnabled) =>
        state == LockState.Locked ? new PingDecision(true, true, soundEnabled) : None;
}

/// Which pings get announced during one lock. A session already announced with the same kind stays quiet.
/// A change of kind always goes through. Pings with no session id fall back to a short debounce.
public sealed class PingGate
{
    private readonly Dictionary<string, AgentPingKind> _announced = new();
    private readonly Dictionary<string, DateTimeOffset> _bare = new();

    public bool Admits(AgentPing ping, DateTimeOffset now)
    {
        if (ping.SessionId is { } session)
        {
            var key = $"{ping.Agent ?? "-"}/{session}";
            if (_announced.TryGetValue(key, out var kind) && kind == ping.Kind) return false;
            _announced[key] = ping.Kind;
            return true;
        }

        var bare = $"{ping.Agent ?? "-"}|{ping.Kind}";
        if (_bare.TryGetValue(bare, out var last) && now - last < PingTiming.BareDebounce) return false;
        _bare[bare] = now;
        return true;
    }

    public void Reset()
    {
        _announced.Clear();
        _bare.Clear();
    }
}

/// Record first, then decide whether to announce. Gating the record dropped a second agent's row.
public static class PingIntake
{
    public static bool Receive(
        AgentPing ping,
        PingDecision decision,
        AgentPingQueue queue,
        PingGate gate,
        DateTimeOffset now)
    {
        if (!decision.ShouldPulse && !decision.ShouldNotify) return false;
        queue.Record(ping);
        return gate.Admits(ping, now);
    }
}

/// One entry per session, in arrival order. The glow speaks for the most urgent outstanding ping.
public sealed class AgentPingQueue
{
    private readonly List<AgentPing> _pings = [];

    public IReadOnlyList<AgentPing> Pings => _pings;
    public bool IsEmpty => _pings.Count == 0;
    public AgentPing? Latest => _pings.Count == 0 ? null : _pings[^1];

    public void Record(AgentPing ping)
    {
        var index = _pings.FindIndex(existing => existing.Id == ping.Id);
        if (index >= 0)
        {
            // A repeat in the same state keeps the original, so the wait time does not reset.
            if (_pings[index].Kind == ping.Kind) return;
            _pings.RemoveAt(index);
        }
        _pings.Add(ping);
    }

    public void Clear() => _pings.Clear();

    public AgentPing? GlowPing =>
        _pings.FindLast(ping => AgentPingKinds.IsUrgent(AgentPingKinds.Status(ping.Kind))) ?? Latest;

    public GlowTone Tone => GlowPing is { } ping
        ? AgentPingKinds.Glow(AgentPingKinds.Status(ping.Kind))
        : GlowTone.Teal;

    public IReadOnlyList<AgentPing> Rows
    {
        get
        {
            var newestFirst = _pings.AsEnumerable().Reverse();
            return newestFirst.Where(IsUrgent).Concat(newestFirst.Where(ping => !IsUrgent(ping))).ToArray();
        }
    }

    private static bool IsUrgent(AgentPing ping) =>
        AgentPingKinds.IsUrgent(AgentPingKinds.Status(ping.Kind));
}

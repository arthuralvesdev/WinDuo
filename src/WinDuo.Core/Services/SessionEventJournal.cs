using System.Collections.Concurrent;

namespace WinDuo.Core.Services;

public enum SessionEventLevel
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public sealed record SessionEvent(
    DateTimeOffset TimestampUtc,
    string InstanceName,
    SessionEventLevel Level,
    string Message);

/// <summary>Bounded, thread-safe in-memory journal of orchestration events (feeds <c>winduo logs</c>).</summary>
public sealed class SessionEventJournal
{
    private readonly ConcurrentQueue<SessionEvent> _events = new();
    private readonly int _capacity;
    private readonly TimeProvider _time;

    public SessionEventJournal(TimeProvider? timeProvider = null, int capacity = 2000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 10);
        _capacity = capacity;
        _time = timeProvider ?? TimeProvider.System;
    }

    public event EventHandler<SessionEvent>? EventRecorded;

    public void Record(string instanceName, SessionEventLevel level, string message)
    {
        var evt = new SessionEvent(_time.GetUtcNow(), instanceName, level, message);
        _events.Enqueue(evt);
        while (_events.Count > _capacity && _events.TryDequeue(out _))
        {
        }

        EventRecorded?.Invoke(this, evt);
    }

    public IReadOnlyList<SessionEvent> Snapshot(string? instanceName = null, int? last = null)
    {
        IEnumerable<SessionEvent> q = _events.ToArray();
        if (instanceName is not null)
        {
            q = q.Where(e => string.Equals(e.InstanceName, instanceName, StringComparison.Ordinal));
        }

        var list = q.ToList();
        return last is int n && n < list.Count ? list.GetRange(list.Count - n, n) : list;
    }
}

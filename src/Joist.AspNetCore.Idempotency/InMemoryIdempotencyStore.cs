namespace Joist.AspNetCore.Idempotency;

/// <summary>
/// Process-local store. Atomic within one process; use a shared store (the Joist.AspNetCore.Idempotency.Redis
/// package, or <see cref="DistributedCacheIdempotencyStore"/>) when running more than one instance.
/// </summary>
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private DateTimeOffset _nextSweep;

    /// <summary>Creates the store.</summary>
    public InMemoryIdempotencyStore(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _nextSweep = _time.GetUtcNow() + SweepInterval;
    }

    /// <inheritdoc />
    public Task<IdempotencyBeginResult> TryBeginAsync(string key, string fingerprint, TimeSpan lockTimeout, CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            SweepIfDue(now);
            if (_entries.TryGetValue(key, out var entry) && entry.ExpiresAt > now)
            {
                return Task.FromResult(entry.Record is null
                    ? IdempotencyBeginResult.InProgress
                    : IdempotencyBeginResult.Completed(entry.Record));
            }

            _entries[key] = new Entry(null, now + lockTimeout);
            return Task.FromResult(IdempotencyBeginResult.Started);
        }
    }

    /// <inheritdoc />
    public Task CompleteAsync(string key, IdempotencyRecord record, TimeSpan expiration, CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            _entries[key] = new Entry(record, now + expiration);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _entries.Remove(key);
        }

        return Task.CompletedTask;
    }

    private void SweepIfDue(DateTimeOffset now)
    {
        if (now < _nextSweep)
        {
            return;
        }

        _nextSweep = now + SweepInterval;
        foreach (var (key, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
            {
                _entries.Remove(key);
            }
        }
    }

    private sealed record Entry(IdempotencyRecord? Record, DateTimeOffset ExpiresAt);
}

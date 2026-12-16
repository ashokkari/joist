namespace Joist.AI.Budgets;

/// <summary>
/// Budget counters in process memory. Reservations are atomic within one process. Counters are lost on
/// restart and aren't shared between instances: use the Joist.AI.Budgets.Redis package for that.
/// </summary>
public sealed class InMemoryAIUsageStore : IAIUsageStore
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, Counter> _counters = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private DateTimeOffset _nextSweep;

    /// <summary>Creates the store.</summary>
    public InMemoryAIUsageStore(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _nextSweep = _time.GetUtcNow() + SweepInterval;
    }

    /// <inheritdoc />
    public ValueTask<AIBudgetReservation> TryReserveAsync(IReadOnlyList<AIBudgetCheck> checks, decimal amount, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checks);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            SweepIfDue(now);
            foreach (var check in checks)
            {
                var counter = Get(check.Key, now);
                if (counter.Spent + counter.Reserved + amount > check.Limit)
                {
                    return ValueTask.FromResult(AIBudgetReservation.Rejected(
                        checks, amount, check, new AIBudgetBalance(counter.Spent, counter.Reserved)));
                }
            }

            foreach (var check in checks)
            {
                var counter = GetOrAdd(check.Key, check.ResetsAt, now);
                counter.Reserved += amount;
            }
        }

        return ValueTask.FromResult(AIBudgetReservation.Accepted(checks, amount));
    }

    /// <inheritdoc />
    public ValueTask CommitAsync(AIBudgetReservation reservation, decimal actualAmount, CancellationToken cancellationToken = default)
    {
        Settle(reservation, actualAmount);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ReleaseAsync(AIBudgetReservation reservation, CancellationToken cancellationToken = default)
    {
        Settle(reservation, 0);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<AIBudgetBalance> GetBalanceAsync(string key, CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var counter = Get(key, now);
            return ValueTask.FromResult(new AIBudgetBalance(counter.Spent, counter.Reserved));
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> TrySetFlagAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_counters.TryGetValue(key, out var existing) && existing.ExpiresAt > now)
            {
                return ValueTask.FromResult(false);
            }

            _counters[key] = new Counter { ExpiresAt = expiresAt };
            return ValueTask.FromResult(true);
        }
    }

    private void Settle(AIBudgetReservation reservation, decimal actualAmount)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        if (!reservation.Succeeded)
        {
            return;
        }

        var now = _time.GetUtcNow();
        lock (_gate)
        {
            foreach (var check in reservation.Checks)
            {
                var counter = GetOrAdd(check.Key, check.ResetsAt, now);
                counter.Reserved = Math.Max(0, counter.Reserved - reservation.Amount);
                counter.Spent += actualAmount;
            }
        }
    }

    private static readonly Counter Empty = new();

    private Counter Get(string key, DateTimeOffset now) =>
        _counters.TryGetValue(key, out var counter) && counter.ExpiresAt > now ? counter : Empty;

    private Counter GetOrAdd(string key, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        if (!_counters.TryGetValue(key, out var counter) || counter.ExpiresAt <= now)
        {
            counter = new Counter { ExpiresAt = expiresAt };
            _counters[key] = counter;
        }

        return counter;
    }

    private void SweepIfDue(DateTimeOffset now)
    {
        if (now < _nextSweep)
        {
            return;
        }

        _nextSweep = now + SweepInterval;
        foreach (var (key, counter) in _counters.ToList())
        {
            if (counter.ExpiresAt <= now)
            {
                _counters.Remove(key);
            }
        }
    }

    private sealed class Counter
    {
        public decimal Spent;
        public decimal Reserved;
        public DateTimeOffset ExpiresAt;
    }
}

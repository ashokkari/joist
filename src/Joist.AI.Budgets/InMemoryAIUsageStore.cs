namespace Joist.AI.Budgets;

/// <summary>
/// Budget counters in process memory. Reservations are atomic within one process. Counters are lost on
/// restart and aren't shared between instances: use the Joist.AI.Budgets.Redis package for that.
/// </summary>
public sealed class InMemoryAIUsageStore : IAIUsageStore
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(5);

    // How long a settled or expired reservation is remembered, so a late or repeated commit or release is safe.
    internal static readonly TimeSpan ReservationMemory = TimeSpan.FromHours(1);

    private readonly Dictionary<string, Counter> _counters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Reservation> _reservations = new(StringComparer.Ordinal);
    private readonly HashSet<string> _operations = new(StringComparer.Ordinal);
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
    public ValueTask<AIBudgetReservation> TryReserveAsync(IReadOnlyList<AIBudgetCheck> checks, decimal amount, CancellationToken cancellationToken = default) =>
        TryReserveAsync(new AIBudgetReservationRequest(checks, amount), cancellationToken);

    /// <inheritdoc />
    public ValueTask<AIBudgetReservation> TryReserveAsync(AIBudgetReservationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Checks);
        ArgumentOutOfRangeException.ThrowIfNegative(request.Amount);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            SweepIfDue(now);
            if (_reservations.ContainsKey(request.Id))
            {
                // A retry of a reservation already made.
                return ValueTask.FromResult(AIBudgetReservation.Accepted(request));
            }

            foreach (var check in request.Checks)
            {
                var counter = Get(check.Key, now);
                if (counter.Spent + counter.Reserved + request.Amount - counter.TopUp > check.Limit)
                {
                    return ValueTask.FromResult(AIBudgetReservation.Rejected(
                        request, check, new AIBudgetBalance(counter.Spent, counter.Reserved) { TopUp = counter.TopUp }));
                }
            }

            foreach (var check in request.Checks)
            {
                GetOrAdd(check.Key, check.ResetsAt, now).Reserved += request.Amount;
            }

            _reservations[request.Id] = new Reservation
            {
                Amount = request.Amount,
                Checks = request.Checks,
                ExpiresAt = request.ExpiresAt,
                ForgetAt = (request.ExpiresAt ?? now) + ReservationMemory,
            };
        }

        return ValueTask.FromResult(AIBudgetReservation.Accepted(request));
    }

    /// <inheritdoc />
    public ValueTask CommitAsync(AIBudgetReservation reservation, decimal actualAmount, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(actualAmount);
        Settle(reservation, actualAmount, commit: true);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask ReleaseAsync(AIBudgetReservation reservation, CancellationToken cancellationToken = default)
    {
        Settle(reservation, 0, commit: false);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<AIBudgetBalance> GetBalanceAsync(string key, CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            var counter = Get(key, now);
            return ValueTask.FromResult(new AIBudgetBalance(counter.Spent, counter.Reserved) { TopUp = counter.TopUp });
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

    /// <inheritdoc />
    public ValueTask<int> RecoverExpiredReservationsAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        var recovered = 0;
        lock (_gate)
        {
            foreach (var reservation in _reservations.Values)
            {
                if (reservation.State == ReservationState.Active && reservation.ExpiresAt <= now)
                {
                    Unreserve(reservation, now);
                    reservation.State = ReservationState.Expired;
                    recovered++;
                }
            }
        }

        return ValueTask.FromResult(recovered);
    }

    /// <inheritdoc />
    public ValueTask<bool> AddTopUpAsync(string key, decimal amount, DateTimeOffset expiresAt, string? operationId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (operationId is not null && !_operations.Add(key + "\n" + operationId))
            {
                return ValueTask.FromResult(false);
            }

            GetOrAdd(key, expiresAt, now).TopUp += amount;
            return ValueTask.FromResult(true);
        }
    }

    private void Settle(AIBudgetReservation reservation, decimal actualAmount, bool commit)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        if (!reservation.Succeeded)
        {
            return;
        }

        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_reservations.TryGetValue(reservation.Id, out var known))
            {
                if (known.State == ReservationState.Settled)
                {
                    return;
                }

                if (known.State == ReservationState.Active)
                {
                    Unreserve(known, now);
                }

                known.State = ReservationState.Settled;
                known.ForgetAt = now + ReservationMemory;
            }
            else
            {
                // Unknown to this store: only record what was spent, once.
                _reservations[reservation.Id] = new Reservation { Checks = reservation.Checks, State = ReservationState.Settled, ForgetAt = now + ReservationMemory };
            }

            if (commit && actualAmount != 0)
            {
                foreach (var check in reservation.Checks)
                {
                    GetOrAdd(check.Key, check.ResetsAt, now).Spent += actualAmount;
                }
            }
        }
    }

    private void Unreserve(Reservation reservation, DateTimeOffset now)
    {
        foreach (var check in reservation.Checks)
        {
            if (_counters.TryGetValue(check.Key, out var counter) && counter.ExpiresAt > now)
            {
                counter.Reserved = Math.Max(0, counter.Reserved - reservation.Amount);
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

        foreach (var (id, reservation) in _reservations.ToList())
        {
            if (reservation.State != ReservationState.Active && reservation.ForgetAt <= now)
            {
                _reservations.Remove(id);
            }
        }
    }

    private sealed class Counter
    {
        public decimal Spent;
        public decimal Reserved;
        public decimal TopUp;
        public DateTimeOffset ExpiresAt;
    }

    private enum ReservationState
    {
        Active,
        Expired,
        Settled,
    }

    private sealed class Reservation
    {
        public decimal Amount;
        public required IReadOnlyList<AIBudgetCheck> Checks;
        public DateTimeOffset? ExpiresAt;
        public DateTimeOffset ForgetAt;
        public ReservationState State;
    }
}

namespace Joist.AI.Budgets;

/// <summary>One budget a call must fit in.</summary>
/// <param name="Key">The counter's key, unique per budget and period, such as <c>tenant:acme:day:2026-12-15</c>.</param>
/// <param name="Limit">The limit. Top-ups on the counter add to it.</param>
/// <param name="ResetsAt">When the period ends. The counter can be deleted after this. <see cref="Never"/> for lifetime budgets.</param>
public sealed record AIBudgetCheck(string Key, decimal Limit, DateTimeOffset ResetsAt)
{
    /// <summary>The <see cref="ResetsAt"/> of a budget that never resets.</summary>
    public static DateTimeOffset Never => DateTimeOffset.MaxValue;

    /// <summary>A limit that never refuses, used for soft limits: the store counts spending without enforcing it.</summary>
    public const decimal NoLimit = 79_228_162_514m;
}

/// <summary>Spent and reserved amounts of one budget counter.</summary>
/// <param name="Spent">Cost of completed calls.</param>
/// <param name="Reserved">Estimated cost of calls still running.</param>
public readonly record struct AIBudgetBalance(decimal Spent, decimal Reserved)
{
    /// <summary>Extra amount added to the counter's limit, with <see cref="IAIUsageStore.AddTopUpAsync"/>.</summary>
    public decimal TopUp { get; init; }
}

/// <summary>What to reserve: an amount on every budget of a call.</summary>
/// <param name="Checks">The budgets.</param>
/// <param name="Amount">The estimated cost to reserve on each one.</param>
public sealed record AIBudgetReservationRequest(IReadOnlyList<AIBudgetCheck> Checks, decimal Amount)
{
    /// <summary>
    /// Identifies the reservation. Reserving again with the same ID returns the first result without
    /// reserving twice, and committing or releasing it more than once has no further effect.
    /// </summary>
    public string Id { get; init; } = AIBudgetReservation.NewId();

    /// <summary>
    /// When the reservation expires if it is neither committed nor released, such as after a crash. Expired
    /// reservations are released by <see cref="IAIUsageStore.RecoverExpiredReservationsAsync"/>. Null: never.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>The result of <see cref="IAIUsageStore.TryReserveAsync(AIBudgetReservationRequest, CancellationToken)"/>.</summary>
public sealed class AIBudgetReservation
{
    private AIBudgetReservation(IReadOnlyList<AIBudgetCheck> checks, decimal amount, AIBudgetCheck? rejectedBy, AIBudgetBalance rejectedBalance, string id, DateTimeOffset? expiresAt)
    {
        Checks = checks;
        Amount = amount;
        RejectedBy = rejectedBy;
        RejectedBalance = rejectedBalance;
        Id = id;
        ExpiresAt = expiresAt;
    }

    /// <summary>A reservation of <paramref name="amount"/> on every check, with a new ID and no expiry.</summary>
    public static AIBudgetReservation Accepted(IReadOnlyList<AIBudgetCheck> checks, decimal amount) =>
        new(checks, amount, null, default, NewId(), null);

    /// <summary>A refusal because <paramref name="check"/> had too little left.</summary>
    public static AIBudgetReservation Rejected(IReadOnlyList<AIBudgetCheck> checks, decimal amount, AIBudgetCheck check, AIBudgetBalance balance) =>
        new(checks, amount, check, balance, NewId(), null);

    /// <summary>A reservation of the request's amount on every check, with its ID and expiry.</summary>
    public static AIBudgetReservation Accepted(AIBudgetReservationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(request.Checks, request.Amount, null, default, request.Id, request.ExpiresAt);
    }

    /// <summary>A refusal of the request because <paramref name="check"/> had too little left.</summary>
    public static AIBudgetReservation Rejected(AIBudgetReservationRequest request, AIBudgetCheck check, AIBudgetBalance balance)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(request.Checks, request.Amount, check, balance, request.Id, request.ExpiresAt);
    }

    /// <summary>True when the amount was reserved on every budget.</summary>
    public bool Succeeded => RejectedBy is null;

    /// <summary>Identifies the reservation, so committing or releasing it twice has no further effect.</summary>
    public string Id { get; }

    /// <summary>When the reservation expires if it is neither committed nor released. Null: never.</summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>The budgets checked.</summary>
    public IReadOnlyList<AIBudgetCheck> Checks { get; }

    /// <summary>The amount reserved on each budget.</summary>
    public decimal Amount { get; }

    /// <summary>When refused: the first budget that had too little left.</summary>
    public AIBudgetCheck? RejectedBy { get; }

    /// <summary>When refused: that budget's balance.</summary>
    public AIBudgetBalance RejectedBalance { get; }

    internal static string NewId() => Guid.NewGuid().ToString("N");
}

/// <summary>
/// Stores budget counters. The default, <see cref="InMemoryAIUsageStore"/>, is per process. To share
/// budgets across several instances, use the Joist.AI.Budgets.Redis package, or implement this with
/// another atomic store (such as a database transaction) and register it as a singleton before calling
/// <c>AddJoistAIBudgets</c>.
/// </summary>
/// <remarks>
/// Members with a default implementation were added after version 1.1. A store written for 1.1 keeps working:
/// its reservations just don't expire, aren't idempotent, and it doesn't support top-ups.
/// </remarks>
public interface IAIUsageStore
{
    /// <summary>
    /// Atomically reserves <paramref name="amount"/> on every check, only if each one still has room:
    /// <c>spent + reserved + amount &lt;= limit + top-up</c>. Reserves on none of them otherwise.
    /// </summary>
    ValueTask<AIBudgetReservation> TryReserveAsync(IReadOnlyList<AIBudgetCheck> checks, decimal amount, CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="TryReserveAsync(IReadOnlyList{AIBudgetCheck}, decimal, CancellationToken)"/>, with an ID
    /// that makes retries safe and an expiry that releases the reservation if its call never ends.
    /// </summary>
    ValueTask<AIBudgetReservation> TryReserveAsync(AIBudgetReservationRequest request, CancellationToken cancellationToken = default) =>
        TryReserveAsync(request.Checks, request.Amount, cancellationToken);

    /// <summary>
    /// Releases a successful reservation and adds the call's actual cost to every counter it covered. If the
    /// reservation already expired, only the cost is added. If it was already committed or released, nothing
    /// happens. A reservation the store doesn't know (one with a fresh ID) only adds the cost.
    /// </summary>
    ValueTask CommitAsync(AIBudgetReservation reservation, decimal actualAmount, CancellationToken cancellationToken = default);

    /// <summary>Releases a successful reservation without spending anything, for a call that failed. Releasing twice has no further effect.</summary>
    ValueTask ReleaseAsync(AIBudgetReservation reservation, CancellationToken cancellationToken = default);

    /// <summary>Reads a counter. A missing or expired counter is zero.</summary>
    ValueTask<AIBudgetBalance> GetBalanceAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets a flag that expires at <paramref name="expiresAt"/>, and returns true only for the caller that set it.
    /// Used to send each budget alert once per period.
    /// </summary>
    ValueTask<bool> TrySetFlagAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases reservations whose <see cref="AIBudgetReservation.ExpiresAt"/> has passed, left behind by calls
    /// that never ended (a crash, a lost connection). Returns how many were released. Called regularly by the
    /// budget engine; safe to call from several processes at once.
    /// </summary>
    ValueTask<int> RecoverExpiredReservationsAsync(CancellationToken cancellationToken = default) => new(0);

    /// <summary>
    /// Adds <paramref name="amount"/> to a counter's limit until it expires, such as credit bought by a tenant.
    /// With an <paramref name="operationId"/>, a retry with the same ID adds nothing and returns false.
    /// </summary>
    ValueTask<bool> AddTopUpAsync(string key, decimal amount, DateTimeOffset expiresAt, string? operationId = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} doesn't support top-ups. Implement IAIUsageStore.AddTopUpAsync, or use the in-memory or Redis store.");
}

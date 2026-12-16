namespace Joist.AI.Budgets;

/// <summary>One budget a call must fit in.</summary>
/// <param name="Key">The counter's key, unique per budget and period, such as <c>tenant:acme:day:2026-12-15</c>.</param>
/// <param name="Limit">The limit.</param>
/// <param name="ResetsAt">When the period ends. The counter can be deleted after this.</param>
public sealed record AIBudgetCheck(string Key, decimal Limit, DateTimeOffset ResetsAt);

/// <summary>Spent and reserved amounts of one budget counter.</summary>
/// <param name="Spent">Cost of completed calls.</param>
/// <param name="Reserved">Estimated cost of calls still running.</param>
public readonly record struct AIBudgetBalance(decimal Spent, decimal Reserved);

/// <summary>The result of <see cref="IAIUsageStore.TryReserveAsync"/>.</summary>
public sealed class AIBudgetReservation
{
    private AIBudgetReservation(IReadOnlyList<AIBudgetCheck> checks, decimal amount, AIBudgetCheck? rejectedBy, AIBudgetBalance rejectedBalance)
    {
        Checks = checks;
        Amount = amount;
        RejectedBy = rejectedBy;
        RejectedBalance = rejectedBalance;
    }

    /// <summary>A reservation of <paramref name="amount"/> on every check.</summary>
    public static AIBudgetReservation Accepted(IReadOnlyList<AIBudgetCheck> checks, decimal amount) =>
        new(checks, amount, null, default);

    /// <summary>A refusal because <paramref name="check"/> had too little left.</summary>
    public static AIBudgetReservation Rejected(IReadOnlyList<AIBudgetCheck> checks, decimal amount, AIBudgetCheck check, AIBudgetBalance balance) =>
        new(checks, amount, check, balance);

    /// <summary>True when the amount was reserved on every budget.</summary>
    public bool Succeeded => RejectedBy is null;

    /// <summary>The budgets checked.</summary>
    public IReadOnlyList<AIBudgetCheck> Checks { get; }

    /// <summary>The amount reserved on each budget.</summary>
    public decimal Amount { get; }

    /// <summary>When refused: the first budget that had too little left.</summary>
    public AIBudgetCheck? RejectedBy { get; }

    /// <summary>When refused: that budget's balance.</summary>
    public AIBudgetBalance RejectedBalance { get; }
}

/// <summary>
/// Stores budget counters. The default, <see cref="InMemoryAIUsageStore"/>, is per process. To share
/// budgets across several instances, use the Joist.AI.Budgets.Redis package, or implement this with
/// another atomic store (such as a database transaction) and register it as a singleton before calling
/// <c>AddJoistAIBudgets</c>.
/// </summary>
public interface IAIUsageStore
{
    /// <summary>
    /// Atomically reserves <paramref name="amount"/> on every check, only if each one still has room:
    /// <c>spent + reserved + amount &lt;= limit</c>. Reserves on none of them otherwise.
    /// </summary>
    ValueTask<AIBudgetReservation> TryReserveAsync(IReadOnlyList<AIBudgetCheck> checks, decimal amount, CancellationToken cancellationToken = default);

    /// <summary>Releases a successful reservation and adds the call's actual cost to every counter it covered.</summary>
    ValueTask CommitAsync(AIBudgetReservation reservation, decimal actualAmount, CancellationToken cancellationToken = default);

    /// <summary>Releases a successful reservation without spending anything, for a call that failed.</summary>
    ValueTask ReleaseAsync(AIBudgetReservation reservation, CancellationToken cancellationToken = default);

    /// <summary>Reads a counter. A missing or expired counter is zero.</summary>
    ValueTask<AIBudgetBalance> GetBalanceAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets a flag that expires at <paramref name="expiresAt"/>, and returns true only for the caller that set it.
    /// Used to send each budget alert once per period.
    /// </summary>
    ValueTask<bool> TrySetFlagAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);
}

namespace Joist.AI.Budgets;

/// <summary>Spending limits for one period. A null limit means no limit.</summary>
public sealed class AIBudgetLimits
{
    /// <summary>Limit per UTC day.</summary>
    public decimal? PerDay { get; set; }

    /// <summary>Limit per UTC calendar month.</summary>
    public decimal? PerMonth { get; set; }

    internal bool IsEmpty => PerDay is null && PerMonth is null;
}

/// <summary>Options for <see cref="AIBudgetServiceCollectionExtensions.AddJoistAIBudgets"/>.</summary>
public sealed class AIBudgetOptions
{
    private readonly Dictionary<string, AIBudgetLimits> _tenantOverrides = new(StringComparer.Ordinal);

    /// <summary>Model prices, per million tokens. Required for budgets and costs.</summary>
    public AIPriceTable Prices { get; } = new();

    /// <summary>Limits for all calls together, whatever the tenant.</summary>
    public AIBudgetLimits Total { get; } = new();

    /// <summary>Limits for each tenant. Override them for one tenant with <see cref="ForTenant"/>.</summary>
    public AIBudgetLimits PerTenant { get; } = new();

    /// <summary>Limits for each user, counted within their tenant.</summary>
    public AIBudgetLimits PerUser { get; } = new();

    /// <summary>
    /// Sets different limits for one tenant, such as a customer on a larger plan. They replace
    /// <see cref="PerTenant"/> for that tenant.
    /// </summary>
    public AIBudgetOptions ForTenant(string tenant, decimal? perDay = null, decimal? perMonth = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        _tenantOverrides[tenant] = new AIBudgetLimits { PerDay = perDay, PerMonth = perMonth };
        return this;
    }

    /// <summary>
    /// The most model calls allowed in one <see cref="AIUsageScope"/>, such as one HTTP request.
    /// Stops agents that loop. Null means no limit. Default: null.
    /// </summary>
    public int? MaxCallsPerScope { get; set; }

    /// <summary>
    /// How many times the same model may receive the exact same messages in one <see cref="AIUsageScope"/>.
    /// A repeat beyond this usually means an agent is stuck. Null means no limit. Default: 3.
    /// </summary>
    public int? MaxIdenticalCallsPerScope { get; set; } = 3;

    /// <summary>
    /// Output tokens reserved for a call that doesn't set <c>ChatOptions.MaxOutputTokens</c>, while it runs.
    /// Budgets check the estimated cost before a call, so concurrent calls can't all spend the same
    /// remaining budget. Default: 1,024.
    /// </summary>
    public int DefaultReservedOutputTokens { get; set; } = 1024;

    /// <summary>
    /// A cheaper model to switch to once a budget that applies to the call is used up to
    /// <see cref="FallbackAt"/>. Needs a price too. Default: none.
    /// </summary>
    public string? FallbackModel { get; set; }

    /// <summary>The fraction of a budget (0 to 1) at which calls switch to <see cref="FallbackModel"/>. Default: 0.9.</summary>
    public double FallbackAt { get; set; } = 0.9;

    /// <summary>The fraction of a budget (0 to 1) at which <see cref="OnBudgetAlert"/> runs, once per budget and period. Default: 0.9.</summary>
    public double AlertAt { get; set; } = 0.9;

    /// <summary>Runs once when a budget reaches <see cref="AlertAt"/> in a period. A warning is also logged.</summary>
    public Func<AIBudgetAlert, CancellationToken, ValueTask>? OnBudgetAlert { get; set; }

    /// <summary>Runs after every call with its tokens and cost, for your own reporting or storage.</summary>
    public Func<AIUsageRecord, CancellationToken, ValueTask>? OnUsage { get; set; }

    /// <summary>
    /// When true (the default), a call to a model with no price fails before it is sent, so nothing escapes
    /// the budgets. When false, such calls are allowed, cost 0 and are logged as a warning.
    /// </summary>
    public bool RequirePrices { get; set; } = true;

    internal AIBudgetLimits LimitsForTenant(string tenant) =>
        _tenantOverrides.TryGetValue(tenant, out var limits) ? limits : PerTenant;

    internal void Validate()
    {
        if (FallbackAt is <= 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(FallbackAt), "FallbackAt must be greater than 0 and at most 1.");
        }

        if (AlertAt is <= 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(AlertAt), "AlertAt must be greater than 0 and at most 1.");
        }

        if (DefaultReservedOutputTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(DefaultReservedOutputTokens), "DefaultReservedOutputTokens can't be negative.");
        }

        if (FallbackModel is not null && !Prices.TryFind(FallbackModel, out _))
        {
            throw new InvalidOperationException($"FallbackModel '{FallbackModel}' has no price. Add it with Prices.Add(\"{FallbackModel}\", input, output).");
        }
    }
}

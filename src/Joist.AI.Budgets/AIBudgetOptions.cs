namespace Joist.AI.Budgets;

/// <summary>Spending limits for one budget, per period. A null limit means no limit.</summary>
public sealed class AIBudgetLimits
{
    /// <summary>Limit per hour.</summary>
    public decimal? PerHour { get; set; }

    /// <summary>Limit per day.</summary>
    public decimal? PerDay { get; set; }

    /// <summary>Limit per week, starting on <see cref="AIBudgetOptions.FirstDayOfWeek"/>.</summary>
    public decimal? PerWeek { get; set; }

    /// <summary>Limit per month, starting on <see cref="MonthStartsOnDay"/> or <see cref="AIBudgetOptions.MonthStartsOnDay"/>.</summary>
    public decimal? PerMonth { get; set; }

    /// <summary>
    /// A limit that never resets. With a limit of 0, add prepaid credit with <see cref="AIBudgetTopUps"/>.
    /// </summary>
    public decimal? Lifetime { get; set; }

    /// <summary>
    /// When true, these limits never refuse a call: they only raise alerts (including past 100%, see
    /// <see cref="AIBudgetOptions.AlertThresholds"/>) and count toward fallback models. Default: false.
    /// </summary>
    public bool Soft { get; set; }

    /// <summary>The time zone of these budgets' periods, such as a tenant's. Null uses <see cref="AIBudgetOptions.TimeZone"/>.</summary>
    public TimeZoneInfo? TimeZone { get; set; }

    /// <summary>The day of the month (1 to 28) monthly periods start on, such as a tenant's billing day. Null uses <see cref="AIBudgetOptions.MonthStartsOnDay"/>.</summary>
    public int? MonthStartsOnDay { get; set; }

    internal bool IsEmpty => PerHour is null && PerDay is null && PerWeek is null && PerMonth is null && Lifetime is null;

    internal IEnumerable<(AIBudgetPeriod Period, decimal Limit)> Periods()
    {
        if (PerHour is { } hour)
        {
            yield return (AIBudgetPeriod.Hour, hour);
        }

        if (PerDay is { } day)
        {
            yield return (AIBudgetPeriod.Day, day);
        }

        if (PerWeek is { } week)
        {
            yield return (AIBudgetPeriod.Week, week);
        }

        if (PerMonth is { } month)
        {
            yield return (AIBudgetPeriod.Month, month);
        }

        if (Lifetime is { } lifetime)
        {
            yield return (AIBudgetPeriod.Lifetime, lifetime);
        }
    }

    internal void Validate(string name)
    {
        foreach (var (period, limit) in Periods())
        {
            if (limit < 0)
            {
                throw new ArgumentOutOfRangeException(name, $"The {period} limit of {name} can't be negative.");
            }
        }

        if (MonthStartsOnDay is < 1 or > 28)
        {
            throw new ArgumentOutOfRangeException(name, $"MonthStartsOnDay of {name} must be from 1 to 28.");
        }
    }
}

/// <summary>What a model can do, so a fallback model is used only for calls it can serve.</summary>
[Flags]
public enum AIModelCapabilities
{
    /// <summary>Text in and out only.</summary>
    None = 0,

    /// <summary>Tool (function) calling. Needed by calls whose <c>ChatOptions.Tools</c> isn't empty.</summary>
    Tools = 1,

    /// <summary>Image input. Needed by calls whose messages contain an image.</summary>
    Vision = 2,

    /// <summary>JSON output that follows a schema. Needed by calls with a JSON schema response format.</summary>
    StructuredOutput = 4,

    /// <summary>Everything above.</summary>
    All = Tools | Vision | StructuredOutput,
}

/// <summary>A cheaper model that calls switch to once a budget is used up to <paramref name="At"/>.</summary>
/// <param name="At">The fraction of a budget, from 0 to 1, at which this tier starts.</param>
/// <param name="Model">The model to use. Needs a price.</param>
/// <param name="Capabilities">What the model can do. A call that needs more keeps a tier that can serve it, or its own model.</param>
public sealed record AIFallbackTier(double At, string Model, AIModelCapabilities Capabilities = AIModelCapabilities.All);

/// <summary>What happens to calls when the budget store (such as Redis) can't be reached.</summary>
public enum AIStoreFailureMode
{
    /// <summary>
    /// Refuse calls with <see cref="AIUsageLimitException"/> (<see cref="AIUsageLimitReason.StoreUnavailable"/>).
    /// Nothing can overspend. The default.
    /// </summary>
    FailClosed,

    /// <summary>
    /// Allow calls without a budget check. Their cost is added to the store when it is back, if it is back by
    /// the time the call ends. Spending is unlimited during the outage.
    /// </summary>
    FailOpen,

    /// <summary>
    /// Check calls against an in-memory store in each process, with the same limits, until the store is back.
    /// Each instance can then spend up to each limit on its own. Costs are also added to the shared store if it
    /// is back by the time the call ends.
    /// </summary>
    LocalFallback,
}

/// <summary>Options for <see cref="AIBudgetServiceCollectionExtensions.AddJoistAIBudgets"/>.</summary>
public sealed class AIBudgetOptions
{
    private readonly Dictionary<(AIBudgetLevel Level, string? Name, string Value), AIBudgetLimits> _overrides = new(OverrideComparer.Instance);
    private readonly Dictionary<string, AIBudgetLimits> _attributes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Model prices, per million tokens. Required for budgets and costs.</summary>
    public AIPriceTable Prices { get; } = new();

    /// <summary>Limits for all calls together, whatever the tenant.</summary>
    public AIBudgetLimits Total { get; } = new();

    /// <summary>Limits for each tenant. Override them for one tenant with <see cref="ForTenant(string, Action{AIBudgetLimits})"/>.</summary>
    public AIBudgetLimits PerTenant { get; } = new();

    /// <summary>Limits for each user, counted within their tenant.</summary>
    public AIBudgetLimits PerUser { get; } = new();

    /// <summary>
    /// Limits for each feature (from <see cref="AIUsageScope.Feature"/>), across all tenants. Override them for
    /// one feature with <see cref="ForFeature"/>.
    /// </summary>
    public AIBudgetLimits PerFeature { get; } = new();

    /// <summary>Limits for each feature within each tenant.</summary>
    public AIBudgetLimits PerTenantFeature { get; } = new();

    /// <summary>
    /// Limits for each model, across all tenants. A model is identified by its entry in <see cref="Prices"/>,
    /// so dated versions share their family's budget. Override them for one model with <see cref="ForModel"/>.
    /// </summary>
    public AIBudgetLimits PerModel { get; } = new();

    /// <summary>
    /// Limits for each value of a scope attribute, such as each project, agent or workflow. Set the attribute
    /// with <see cref="AIUsageScope.Begin(string?, string?, string?, IReadOnlyDictionary{string, string}?)"/>.
    /// </summary>
    /// <param name="name">The attribute's name, such as "project". Ignores case.</param>
    public AIBudgetLimits PerAttribute(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        if (!_attributes.TryGetValue(name, out var limits))
        {
            limits = new AIBudgetLimits();
            _attributes[name] = limits;
        }

        return limits;
    }

    /// <summary>
    /// Sets different daily and monthly limits for one tenant, such as a customer on a larger plan. They replace
    /// <see cref="PerTenant"/> for that tenant.
    /// </summary>
    public AIBudgetOptions ForTenant(string tenant, decimal? perDay = null, decimal? perMonth = null) =>
        ForTenant(tenant, l =>
        {
            l.PerDay = perDay;
            l.PerMonth = perMonth;
        });

    /// <summary>Sets different limits for one tenant. They replace <see cref="PerTenant"/> for that tenant.</summary>
    public AIBudgetOptions ForTenant(string tenant, Action<AIBudgetLimits> configure) =>
        Override(AIBudgetLevel.Tenant, null, tenant, configure);

    /// <summary>Sets different limits for one feature. They replace <see cref="PerFeature"/> for that feature.</summary>
    public AIBudgetOptions ForFeature(string feature, Action<AIBudgetLimits> configure) =>
        Override(AIBudgetLevel.Feature, null, feature, configure);

    /// <summary>
    /// Sets different limits for one model, named as in <see cref="Prices"/>. They replace <see cref="PerModel"/>
    /// for that model.
    /// </summary>
    public AIBudgetOptions ForModel(string model, Action<AIBudgetLimits> configure) =>
        Override(AIBudgetLevel.Model, null, model, configure);

    /// <summary>
    /// Sets different limits for one value of an attribute, such as one project. They replace
    /// <see cref="PerAttribute"/> for that value.
    /// </summary>
    public AIBudgetOptions ForAttribute(string name, string value, Action<AIBudgetLimits> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _ = PerAttribute(name);
        return Override(AIBudgetLevel.Attribute, name.Trim(), value, configure);
    }

    /// <summary>
    /// The time zone budget periods follow: when a day, week or month starts. Default: UTC.
    /// Override it for one budget with <see cref="AIBudgetLimits.TimeZone"/>.
    /// </summary>
    public TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.Utc;

    /// <summary>The first day of weekly periods. Default: Monday.</summary>
    public DayOfWeek FirstDayOfWeek { get; set; } = DayOfWeek.Monday;

    /// <summary>The day of the month (1 to 28) monthly periods start on. Default: 1.</summary>
    public int MonthStartsOnDay { get; set; } = 1;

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
    /// How long a call's reservation holds before it expires. A reservation left behind by a process that
    /// crashed is released after this, so it doesn't block the budget until the period ends. A call that
    /// finishes later is still charged. Default: 10 minutes.
    /// </summary>
    public TimeSpan ReservationTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How often each process releases expired reservations. Default: 30 seconds.</summary>
    public TimeSpan ReservationRecoveryInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>What happens to calls when the budget store can't be reached. Default: <see cref="AIStoreFailureMode.FailClosed"/>.</summary>
    public AIStoreFailureMode OnStoreFailure { get; set; } = AIStoreFailureMode.FailClosed;

    /// <summary>
    /// A cheaper model to switch to once a budget that applies to the call is used up to
    /// <see cref="FallbackAt"/>. Needs a price too. For several tiers, use <see cref="FallbackTiers"/>. Default: none.
    /// </summary>
    public string? FallbackModel { get; set; }

    /// <summary>The fraction of a budget (0 to 1) at which calls switch to <see cref="FallbackModel"/>. Default: 0.9.</summary>
    public double FallbackAt { get; set; } = 0.9;

    /// <summary>
    /// Cheaper models to switch to as budgets fill up, such as a balanced model at 0.8 and an economy model at 0.95.
    /// The tier with the highest threshold reached whose model can serve the call is used. Add them with
    /// <see cref="AddFallback"/>.
    /// </summary>
    public IList<AIFallbackTier> FallbackTiers { get; } = new List<AIFallbackTier>();

    /// <summary>Adds a fallback tier: from <paramref name="at"/> of a budget, calls use <paramref name="model"/>.</summary>
    public AIBudgetOptions AddFallback(double at, string model, AIModelCapabilities capabilities = AIModelCapabilities.All)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        FallbackTiers.Add(new AIFallbackTier(at, model.Trim(), capabilities));
        return this;
    }

    /// <summary>The fraction of a budget (0 to 1) at which <see cref="OnBudgetAlert"/> runs, once per budget and period. Default: 0.9.</summary>
    public double AlertAt { get; set; } = 0.9;

    /// <summary>
    /// Several alert thresholds, such as 0.5, 0.8 and 1.0, each raised once per budget and period. Soft limits
    /// can go past 1, so thresholds above 1 (such as 1.5) work for them. When empty, <see cref="AlertAt"/> is used.
    /// </summary>
    public IList<double> AlertThresholds { get; } = new List<double>();

    /// <summary>Runs once when a budget reaches an alert threshold in a period. A warning is also logged.</summary>
    public Func<AIBudgetAlert, CancellationToken, ValueTask>? OnBudgetAlert { get; set; }

    /// <summary>Runs after every call with its tokens and cost, for your own reporting or storage.</summary>
    public Func<AIUsageRecord, CancellationToken, ValueTask>? OnUsage { get; set; }

    /// <summary>
    /// When true (the default), a call to a model with no price fails before it is sent, so nothing escapes
    /// the budgets. When false, such calls are allowed, cost 0 and are logged as a warning.
    /// </summary>
    public bool RequirePrices { get; set; } = true;

    internal IReadOnlyDictionary<string, AIBudgetLimits> Attributes => _attributes;

    internal AIBudgetLimits LimitsForTenant(string tenant) => Limits(AIBudgetLevel.Tenant, null, tenant, PerTenant);

    internal AIBudgetLimits Limits(AIBudgetLevel level, string? name, string value, AIBudgetLimits fallback) =>
        _overrides.TryGetValue((level, name, value), out var limits) ? limits : fallback;

    internal IReadOnlyList<AIFallbackTier> EffectiveFallbackTiers()
    {
        var tiers = new List<AIFallbackTier>(FallbackTiers);
        if (FallbackModel is not null)
        {
            tiers.Add(new AIFallbackTier(FallbackAt, FallbackModel));
        }

        tiers.Sort((a, b) => b.At.CompareTo(a.At));
        return tiers;
    }

    internal IReadOnlyList<double> EffectiveAlertThresholds() =>
        AlertThresholds.Count == 0 ? [AlertAt] : AlertThresholds.Distinct().Order().ToList();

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

        foreach (var threshold in AlertThresholds)
        {
            if (threshold is <= 0 or > 10 || double.IsNaN(threshold))
            {
                throw new ArgumentOutOfRangeException(nameof(AlertThresholds), "Alert thresholds must be greater than 0 and at most 10.");
            }
        }

        if (DefaultReservedOutputTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(DefaultReservedOutputTokens), "DefaultReservedOutputTokens can't be negative.");
        }

        if (ReservationTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ReservationTimeout), "ReservationTimeout must be positive.");
        }

        if (ReservationRecoveryInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ReservationRecoveryInterval), "ReservationRecoveryInterval must be positive.");
        }

        if (MonthStartsOnDay is < 1 or > 28)
        {
            throw new ArgumentOutOfRangeException(nameof(MonthStartsOnDay), "MonthStartsOnDay must be from 1 to 28.");
        }

        ArgumentNullException.ThrowIfNull(TimeZone);

        if (FallbackModel is not null && !Prices.TryFind(FallbackModel, out _))
        {
            throw new InvalidOperationException($"FallbackModel '{FallbackModel}' has no price. Add it with Prices.Add(\"{FallbackModel}\", input, output).");
        }

        foreach (var tier in FallbackTiers)
        {
            if (tier.At is <= 0 or > 1 || double.IsNaN(tier.At))
            {
                throw new ArgumentOutOfRangeException(nameof(FallbackTiers), $"The fallback tier for '{tier.Model}' must start above 0 and at most at 1.");
            }

            if (!Prices.TryFind(tier.Model, out _))
            {
                throw new InvalidOperationException($"Fallback model '{tier.Model}' has no price. Add it with Prices.Add(\"{tier.Model}\", input, output).");
            }
        }

        Total.Validate(nameof(Total));
        PerTenant.Validate(nameof(PerTenant));
        PerUser.Validate(nameof(PerUser));
        PerFeature.Validate(nameof(PerFeature));
        PerTenantFeature.Validate(nameof(PerTenantFeature));
        PerModel.Validate(nameof(PerModel));
        foreach (var (name, limits) in _attributes)
        {
            limits.Validate($"PerAttribute(\"{name}\")");
        }

        foreach (var (key, limits) in _overrides)
        {
            limits.Validate($"the {key.Level} override for '{key.Value}'");
        }
    }

    private AIBudgetOptions Override(AIBudgetLevel level, string? name, string value, Action<AIBudgetLimits> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        ArgumentNullException.ThrowIfNull(configure);
        var limits = new AIBudgetLimits();
        configure(limits);
        _overrides[(level, name, value.Trim())] = limits;
        return this;
    }

    private sealed class OverrideComparer : IEqualityComparer<(AIBudgetLevel Level, string? Name, string Value)>
    {
        public static readonly OverrideComparer Instance = new();

        // Tenants and features match exactly, as scopes give them; models and attribute names ignore case.
        public bool Equals((AIBudgetLevel Level, string? Name, string Value) x, (AIBudgetLevel Level, string? Name, string Value) y) =>
            x.Level == y.Level
            && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Value, y.Value, x.Level == AIBudgetLevel.Model ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        public int GetHashCode((AIBudgetLevel Level, string? Name, string Value) obj) =>
            HashCode.Combine(
                obj.Level,
                obj.Name is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Name),
                obj.Level == AIBudgetLevel.Model ? StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Value) : StringComparer.Ordinal.GetHashCode(obj.Value));
    }
}

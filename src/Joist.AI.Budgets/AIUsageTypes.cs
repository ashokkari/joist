namespace Joist.AI.Budgets;

/// <summary>Who a budget applies to.</summary>
public enum AIBudgetLevel
{
    /// <summary>All calls together.</summary>
    Total,

    /// <summary>One tenant.</summary>
    Tenant,

    /// <summary>One user within a tenant.</summary>
    User,

    /// <summary>One feature, across all tenants. See <see cref="AIBudgetOptions.PerFeature"/>.</summary>
    Feature,

    /// <summary>One model, across all tenants. See <see cref="AIBudgetOptions.PerModel"/>.</summary>
    Model,

    /// <summary>One feature within one tenant. See <see cref="AIBudgetOptions.PerTenantFeature"/>.</summary>
    TenantFeature,

    /// <summary>One value of a scope attribute, such as a project or agent. See <see cref="AIBudgetOptions.PerAttribute"/>.</summary>
    Attribute,
}

/// <summary>The period a budget covers, in <see cref="AIBudgetOptions.TimeZone"/> (UTC by default).</summary>
public enum AIBudgetPeriod
{
    /// <summary>A day.</summary>
    Day,

    /// <summary>A month, starting on <see cref="AIBudgetOptions.MonthStartsOnDay"/> (the 1st by default).</summary>
    Month,

    /// <summary>An hour.</summary>
    Hour,

    /// <summary>A week, starting on <see cref="AIBudgetOptions.FirstDayOfWeek"/>.</summary>
    Week,

    /// <summary>No period: the budget never resets. With a limit of 0 and top-ups, it works as prepaid credit.</summary>
    Lifetime,
}

/// <summary>The current state of one budget.</summary>
/// <param name="Level">Who the budget applies to.</param>
/// <param name="Period">The period it covers.</param>
/// <param name="Tenant">The tenant, for tenant and user budgets.</param>
/// <param name="User">The user, for user budgets.</param>
/// <param name="Spent">Cost of completed calls in this period.</param>
/// <param name="Reserved">Estimated cost of calls still running.</param>
/// <param name="Limit">The limit.</param>
/// <param name="ResetsAt">When the period ends.</param>
public sealed record AIBudgetUsage(
    AIBudgetLevel Level,
    AIBudgetPeriod Period,
    string? Tenant,
    string? User,
    decimal Spent,
    decimal Reserved,
    decimal Limit,
    DateTimeOffset ResetsAt)
{
    /// <summary>What can still be spent: the limit plus top-ups, minus spent and reserved, never below 0.</summary>
    public decimal Remaining => Math.Max(0, Limit + TopUp - Spent - Reserved);

    /// <summary>A readable name, such as "tenant 'acme' daily budget".</summary>
    public string Name => AIBudgetText.Describe(Level, Period, Tenant, User, Subject, AttributeName);

    /// <summary>For feature, model and attribute budgets: the feature, model or attribute value.</summary>
    public string? Subject { get; init; }

    /// <summary>For attribute budgets: the attribute's name, such as "project".</summary>
    public string? AttributeName { get; init; }

    /// <summary>Extra amount added to the limit for this period by <see cref="AIBudgetTopUps"/>.</summary>
    public decimal TopUp { get; init; }

    /// <summary>True for a soft limit, which raises alerts but never refuses calls.</summary>
    public bool IsSoft { get; init; }

    /// <summary>The store key of this budget's counter for the current period.</summary>
    public string Key { get; init; } = "";
}

/// <summary>Raised once when a budget reaches <see cref="AIBudgetOptions.AlertAt"/> in a period.</summary>
/// <param name="Budget">The budget's state after the call that reached the threshold.</param>
/// <param name="Threshold">The configured threshold, from 0 to 1.</param>
public sealed record AIBudgetAlert(AIBudgetUsage Budget, double Threshold)
{
    /// <summary>True when spending has gone past the limit, which only a soft limit allows.</summary>
    public bool Exceeded => Budget.Spent > Budget.Limit + Budget.TopUp;
}

/// <summary>The tokens and cost of one model call.</summary>
public sealed record AIUsageRecord
{
    /// <summary>The model that answered, or the requested model if the response didn't say.</summary>
    public required string? Model { get; init; }

    /// <summary>The tenant from the current <see cref="AIUsageScope"/>.</summary>
    public string? Tenant { get; init; }

    /// <summary>The user from the current <see cref="AIUsageScope"/>.</summary>
    public string? User { get; init; }

    /// <summary>The feature from the current <see cref="AIUsageScope"/>.</summary>
    public string? Feature { get; init; }

    /// <summary>Input tokens, including cached ones.</summary>
    public long InputTokens { get; init; }

    /// <summary>Cached input tokens, as reported by the provider.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>Output tokens, including reasoning tokens.</summary>
    public long OutputTokens { get; init; }

    /// <summary>Estimated cost from the price table. It is not the provider's invoice.</summary>
    public decimal Cost { get; init; }

    /// <summary>
    /// True when the provider reported no token counts, so Joist estimated them from the text
    /// (about 4 characters per token).
    /// </summary>
    public bool IsEstimated { get; init; }

    /// <summary>True when the call was made with a cheaper fallback model because a budget was nearly used up.</summary>
    public bool UsedFallbackModel { get; init; }

    /// <summary>True for a streaming call.</summary>
    public bool Streaming { get; init; }

    /// <summary>How long the call took.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>The model the caller asked for, before any fallback.</summary>
    public string? RequestedModel { get; init; }

    /// <summary>
    /// The cost reserved before the call, from the estimated input and the output limit. Compare it with
    /// <see cref="Cost"/> to see how close estimates are.
    /// </summary>
    public decimal EstimatedCost { get; init; }

    /// <summary>
    /// False for a streaming call that ended early: it failed, was cancelled, or the caller stopped reading.
    /// Its tokens are what the provider reported, or an estimate from the text received.
    /// </summary>
    public bool IsComplete { get; init; } = true;

    /// <summary>Attributes of the <see cref="AIUsageScope"/>, such as project or agent.</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; init; } = new Dictionary<string, string>();
}

/// <summary>Why a call was refused.</summary>
public enum AIUsageLimitReason
{
    /// <summary>The call's estimated cost doesn't fit in a budget.</summary>
    BudgetExceeded,

    /// <summary>The scope already made <see cref="AIBudgetOptions.MaxCallsPerScope"/> calls.</summary>
    TooManyCalls,

    /// <summary>The same messages were already sent <see cref="AIBudgetOptions.MaxIdenticalCallsPerScope"/> times in the scope.</summary>
    RepeatedCall,

    /// <summary>
    /// The budget store couldn't be reached, and it is set to refuse calls then (fail closed). In ASP.NET Core,
    /// return it as <c>503 Service Unavailable</c>.
    /// </summary>
    StoreUnavailable,
}

/// <summary>
/// Thrown before a model call that would break a budget or a call limit. Nothing is sent to the provider.
/// In ASP.NET Core, return it as <c>429 Too Many Requests</c>.
/// </summary>
public sealed class AIUsageLimitException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public AIUsageLimitException(AIUsageLimitReason reason, string message, AIBudgetUsage? budget = null)
        : base(message)
    {
        Reason = reason;
        Budget = budget;
    }

    /// <summary>Creates the exception with the error that caused it, such as a store connection failure.</summary>
    public AIUsageLimitException(AIUsageLimitReason reason, string message, Exception innerException)
        : base(message, innerException)
    {
        Reason = reason;
    }

    /// <summary>Why the call was refused.</summary>
    public AIUsageLimitReason Reason { get; }

    /// <summary>For <see cref="AIUsageLimitReason.BudgetExceeded"/>: the budget that was full.</summary>
    public AIBudgetUsage? Budget { get; }
}

internal static class AIBudgetText
{
    public static string Describe(AIBudgetLevel level, AIBudgetPeriod period, string? tenant, string? user, string? subject = null, string? attribute = null)
    {
        var when = Adjective(period);
        return level switch
        {
            AIBudgetLevel.Total => $"total {when} budget",
            AIBudgetLevel.Tenant => $"tenant '{tenant}' {when} budget",
            AIBudgetLevel.User => $"user '{user}' (tenant '{tenant}') {when} budget",
            AIBudgetLevel.Feature => $"feature '{subject}' {when} budget",
            AIBudgetLevel.Model => $"model '{subject}' {when} budget",
            AIBudgetLevel.TenantFeature => $"feature '{subject}' (tenant '{tenant}') {when} budget",
            _ => $"{attribute} '{subject}' {when} budget",
        };
    }

    public static string Adjective(AIBudgetPeriod period) => period switch
    {
        AIBudgetPeriod.Hour => "hourly",
        AIBudgetPeriod.Day => "daily",
        AIBudgetPeriod.Week => "weekly",
        AIBudgetPeriod.Month => "monthly",
        _ => "lifetime",
    };
}

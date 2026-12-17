using Joist.AI.Budgets.Internal;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Joist.AI.Budgets;

/// <summary>Reads the current state of budgets, for dashboards or to tell users what they have left, and estimates calls.</summary>
public sealed class AIBudgetStatus
{
    private readonly AIBudgetEngine _engine;

    internal AIBudgetStatus(AIBudgetEngine engine) => _engine = engine;

    /// <summary>
    /// Returns every configured budget that applies to calls for <paramref name="tenant"/> and <paramref name="user"/>,
    /// for the current periods: the total budgets, then the tenant's, then the user's.
    /// </summary>
    public ValueTask<IReadOnlyList<AIBudgetUsage>> GetAsync(string? tenant = null, string? user = null, CancellationToken cancellationToken = default) =>
        _engine.GetUsageAsync(string.IsNullOrWhiteSpace(tenant) ? null : tenant.Trim(), string.IsNullOrWhiteSpace(user) ? null : user.Trim(), cancellationToken);

    /// <summary>Returns one budget's state for each of its configured periods, such as a feature's or a project's.</summary>
    public ValueTask<IReadOnlyList<AIBudgetUsage>> GetAsync(AIBudgetTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return _engine.GetUsageAsync(target, cancellationToken);
    }

    /// <summary>
    /// Estimates the most a call could cost: its input (about 4 characters per token) plus
    /// <c>MaxOutputTokens</c> (or <see cref="AIBudgetOptions.DefaultReservedOutputTokens"/>) of output, at
    /// <c>ModelId</c>'s price. This is what the call would reserve. Null when the model has no price.
    /// </summary>
    public decimal? EstimateCost(IEnumerable<ChatMessage> messages, ChatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return _engine.EstimateCost(messages, options);
    }

    /// <summary>
    /// Advises whether a call would fit in every budget that applies to it now, for the current
    /// <see cref="AIUsageScope"/>. It reserves nothing, so a concurrent call can still take the room: the call itself
    /// is checked again when it is made.
    /// </summary>
    public ValueTask<bool> CanAffordAsync(IEnumerable<ChatMessage> messages, ChatOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return _engine.CanAffordAsync(messages, options, cancellationToken);
    }

    /// <summary>
    /// Releases reservations left by calls that never ended, such as after a crash. This runs on its own every
    /// <see cref="AIBudgetOptions.ReservationRecoveryInterval"/> while calls are made; call it to run it now.
    /// </summary>
    public ValueTask<int> RecoverExpiredReservationsAsync(CancellationToken cancellationToken = default) =>
        _engine.RecoverExpiredReservationsAsync(cancellationToken);
}

/// <summary>
/// Adds credit to a budget for its current period, such as a tenant buying more AI usage this month. For prepaid
/// credit, set a <see cref="AIBudgetLimits.Lifetime"/> limit of 0 and top it up.
/// </summary>
public sealed class AIBudgetTopUps
{
    private readonly AIBudgetEngine _engine;

    internal AIBudgetTopUps(AIBudgetEngine engine) => _engine = engine;

    /// <summary>
    /// Adds <paramref name="amount"/> to the limit of <paramref name="target"/>'s <paramref name="period"/> budget,
    /// until that period ends. Returns false when <paramref name="operationId"/> (such as a payment ID) was already
    /// applied to that budget and period, so retries can't add credit twice.
    /// </summary>
    /// <exception cref="InvalidOperationException">No such budget is configured.</exception>
    public ValueTask<bool> AddAsync(AIBudgetTarget target, AIBudgetPeriod period, decimal amount, string? operationId = null, CancellationToken cancellationToken = default) =>
        _engine.AddTopUpAsync(target, period, amount, string.IsNullOrWhiteSpace(operationId) ? null : operationId.Trim(), cancellationToken);
}

/// <summary>Registers Joist AI budgets.</summary>
public static class AIBudgetServiceCollectionExtensions
{
    /// <summary>
    /// Registers prices, budgets and limits, the in-memory budget store (unless an <see cref="IAIUsageStore"/> is
    /// already registered), <see cref="AIBudgetStatus"/> and <see cref="AIBudgetTopUps"/>. Then add the middleware to your chat client with
    /// <see cref="UseJoistBudgets"/>.
    /// </summary>
    public static IServiceCollection AddJoistAIBudgets(this IServiceCollection services, Action<AIBudgetOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new AIBudgetOptions();
        configure(options);
        options.Validate();

        services.AddSingleton(options);
        services.TryAddSingleton<IAIUsageStore>(sp => new InMemoryAIUsageStore(sp.GetService<TimeProvider>()));
        services.TryAddSingleton(sp => new AIBudgetEngine(
            sp.GetRequiredService<AIBudgetOptions>(),
            sp.GetRequiredService<IAIUsageStore>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Joist.AI.Budgets")));
        services.TryAddSingleton(sp => new AIBudgetStatus(sp.GetRequiredService<AIBudgetEngine>()));
        services.TryAddSingleton(sp => new AIBudgetTopUps(sp.GetRequiredService<AIBudgetEngine>()));
        return services;
    }

    /// <summary>
    /// Adds <see cref="BudgetChatClient"/> to the pipeline. Call it after <c>UseFunctionInvocation()</c>, so every
    /// round trip to the model is checked and counted. Needs <see cref="AddJoistAIBudgets"/>.
    /// </summary>
    public static ChatClientBuilder UseJoistBudgets(this ChatClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use((inner, services) =>
        {
            var engine = services.GetService<AIBudgetEngine>()
                ?? throw new InvalidOperationException("UseJoistBudgets() needs services.AddJoistAIBudgets(...) to be called first.");
            return new BudgetChatClient(inner, engine);
        });
    }
}

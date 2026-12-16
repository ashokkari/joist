using Keel.AI.Budgets.Internal;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Keel.AI.Budgets;

/// <summary>Reads the current state of budgets, for dashboards or to tell users what they have left.</summary>
public sealed class AIBudgetStatus
{
    private readonly AIBudgetEngine _engine;

    internal AIBudgetStatus(AIBudgetEngine engine) => _engine = engine;

    /// <summary>
    /// Returns every configured budget that applies to calls for <paramref name="tenant"/> and <paramref name="user"/>,
    /// for the current day and month: the total budgets, then the tenant's, then the user's.
    /// </summary>
    public ValueTask<IReadOnlyList<AIBudgetUsage>> GetAsync(string? tenant = null, string? user = null, CancellationToken cancellationToken = default) =>
        _engine.GetUsageAsync(string.IsNullOrWhiteSpace(tenant) ? null : tenant.Trim(), string.IsNullOrWhiteSpace(user) ? null : user.Trim(), cancellationToken);
}

/// <summary>Registers Keel AI budgets.</summary>
public static class AIBudgetServiceCollectionExtensions
{
    /// <summary>
    /// Registers prices, budgets and limits, the in-memory budget store (unless an <see cref="IAIUsageStore"/> is
    /// already registered) and <see cref="AIBudgetStatus"/>. Then add the middleware to your chat client with
    /// <see cref="UseKeelBudgets"/>.
    /// </summary>
    public static IServiceCollection AddKeelAIBudgets(this IServiceCollection services, Action<AIBudgetOptions> configure)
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
            sp.GetService<ILoggerFactory>()?.CreateLogger("Keel.AI.Budgets")));
        services.TryAddSingleton(sp => new AIBudgetStatus(sp.GetRequiredService<AIBudgetEngine>()));
        return services;
    }

    /// <summary>
    /// Adds <see cref="BudgetChatClient"/> to the pipeline. Call it after <c>UseFunctionInvocation()</c>, so every
    /// round trip to the model is checked and counted. Needs <see cref="AddKeelAIBudgets"/>.
    /// </summary>
    public static ChatClientBuilder UseKeelBudgets(this ChatClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Use((inner, services) =>
        {
            var engine = services.GetService<AIBudgetEngine>()
                ?? throw new InvalidOperationException("UseKeelBudgets() needs services.AddKeelAIBudgets(...) to be called first.");
            return new BudgetChatClient(inner, engine);
        });
    }
}

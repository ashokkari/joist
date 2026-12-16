using Joist.AI.Budgets;
using Joist.AI.Budgets.Redis;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Redis budget store.</summary>
public static class JoistRedisAIUsageStoreServiceExtensions
{
    /// <summary>
    /// Keeps AI budget counters in Redis, using the <see cref="IConnectionMultiplexer"/> registered in the
    /// service collection. Call it before or after <c>AddJoistAIBudgets(...)</c>.
    /// </summary>
    public static IServiceCollection AddJoistRedisAIUsageStore(this IServiceCollection services, Action<RedisAIUsageStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new RedisAIUsageStoreOptions();
        configure?.Invoke(options);

        services.Replace(ServiceDescriptor.Singleton<IAIUsageStore>(sp => new RedisAIUsageStore(
            sp.GetService<IConnectionMultiplexer>() ?? throw new InvalidOperationException(
                "AddJoistRedisAIUsageStore needs an IConnectionMultiplexer. Register one with " +
                "services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect(\"...\")), " +
                "or pass a connection string to AddJoistRedisAIUsageStore."),
            options,
            sp.GetService<TimeProvider>())));
        return services;
    }

    /// <summary>
    /// Keeps AI budget counters in Redis, connecting with <paramref name="configuration"/> (for example
    /// <c>localhost:6379</c>) unless an <see cref="IConnectionMultiplexer"/> is already registered.
    /// </summary>
    public static IServiceCollection AddJoistRedisAIUsageStore(this IServiceCollection services, string configuration, Action<RedisAIUsageStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        services.TryAddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(configuration));
        return services.AddJoistRedisAIUsageStore(configure);
    }
}

using Joist.AspNetCore.Idempotency;
using Joist.AspNetCore.Idempotency.Redis;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Redis idempotency store.</summary>
public static class JoistRedisIdempotencyServiceExtensions
{
    /// <summary>
    /// Stores idempotency keys in Redis, using the <see cref="IConnectionMultiplexer"/> registered in the
    /// service collection. Call it before or after <c>AddJoistIdempotency()</c>.
    /// </summary>
    public static IServiceCollection AddJoistRedisIdempotencyStore(this IServiceCollection services, Action<RedisIdempotencyStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<RedisIdempotencyStoreOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.Replace(ServiceDescriptor.Singleton<IIdempotencyStore>(sp => new RedisIdempotencyStore(
            sp.GetService<IConnectionMultiplexer>() ?? throw new InvalidOperationException(
                "AddJoistRedisIdempotencyStore needs an IConnectionMultiplexer. Register one with " +
                "services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect(\"...\")), " +
                "or pass a connection string to AddJoistRedisIdempotencyStore."),
            sp.GetRequiredService<IOptions<RedisIdempotencyStoreOptions>>().Value)));
        return services;
    }

    /// <summary>
    /// Stores idempotency keys in Redis, connecting with <paramref name="configuration"/> (for example
    /// <c>localhost:6379</c>) unless an <see cref="IConnectionMultiplexer"/> is already registered.
    /// </summary>
    public static IServiceCollection AddJoistRedisIdempotencyStore(this IServiceCollection services, string configuration, Action<RedisIdempotencyStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        services.TryAddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(configuration));
        return services.AddJoistRedisIdempotencyStore(configure);
    }
}

using Joist.AspNetCore.Idempotency;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Idempotency setup for apps and endpoints.</summary>
public static class JoistIdempotencyEndpointExtensions
{
    /// <summary>
    /// Makes the endpoint idempotent: a retry with the same <c>Idempotency-Key</c> header gets the
    /// stored response instead of running the handler again.
    /// </summary>
    /// <param name="builder">The endpoint or group.</param>
    /// <param name="required">Reject requests that have no key with 400.</param>
    /// <param name="expiration">Replay window for this endpoint; defaults to <see cref="IdempotencyOptions.Expiration"/>.</param>
    public static TBuilder WithIdempotency<TBuilder>(this TBuilder builder, bool required = false, TimeSpan? expiration = null)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new IdempotencyMetadata(required, expiration));

    /// <summary>
    /// Adds the idempotency middleware. Place it after <c>UseExceptionHandler</c>, authentication and
    /// authorization, so keys are scoped per user and rejected requests never claim a key.
    /// </summary>
    public static IApplicationBuilder UseJoistIdempotency(this IApplicationBuilder app) =>
        app.UseMiddleware<IdempotencyMiddleware>();
}

/// <summary>Idempotency service registration.</summary>
public static class JoistIdempotencyServiceExtensions
{
    /// <summary>Registers idempotency options and the default in-memory store.</summary>
    public static IServiceCollection AddJoistIdempotency(this IServiceCollection services, Action<IdempotencyOptions>? configure = null)
    {
        var options = services.AddOptions<IdempotencyOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddSingleton<IIdempotencyStore>(sp => new InMemoryIdempotencyStore(sp.GetService<TimeProvider>()));
        return services;
    }

    /// <summary>Uses the registered <c>IDistributedCache</c> (Redis, SQL Server, ...) to share keys across instances.</summary>
    public static IServiceCollection AddJoistDistributedIdempotencyStore(this IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton<IIdempotencyStore, DistributedCacheIdempotencyStore>());
        return services;
    }
}

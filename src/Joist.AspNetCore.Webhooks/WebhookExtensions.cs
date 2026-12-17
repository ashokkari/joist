using Joist.AspNetCore.Idempotency;
using Joist.AspNetCore.Webhooks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Webhook endpoints and middleware.</summary>
public static class JoistWebhookEndpointExtensions
{
    /// <summary>
    /// Adds the middleware that verifies webhooks, detects duplicates and runs or queues handlers. Place it
    /// after <c>UseExceptionHandler</c>, and before or after authentication: webhook endpoints are
    /// authenticated by their signature.
    /// </summary>
    public static IApplicationBuilder UseJoistWebhooks(this IApplicationBuilder app) =>
        app.UseMiddleware<WebhookMiddleware>();

    /// <summary>
    /// Maps a POST endpoint that receives webhooks from <paramref name="source"/>. The handler is an
    /// ordinary Minimal API handler: it can take <see cref="WebhookEvent"/>, the deserialized body,
    /// services and a <see cref="CancellationToken"/>. It only runs for verified, first-time events.
    /// </summary>
    public static RouteHandlerBuilder MapWebhook(this IEndpointRouteBuilder endpoints, string pattern, string source, Delegate handler) =>
        endpoints.MapPost(pattern, handler).WithWebhook(source);

    /// <summary>Maps a POST endpoint that receives webhooks from <paramref name="source"/> and passes them to <typeparamref name="THandler"/>.</summary>
    public static RouteHandlerBuilder MapWebhook<THandler>(this IEndpointRouteBuilder endpoints, string pattern, string source)
        where THandler : class, IWebhookHandler =>
        endpoints.MapPost(pattern, static async (WebhookEvent webhook, HttpContext context) =>
        {
            var handler = ActivatorUtilities.GetServiceOrCreateInstance<THandler>(context.RequestServices);
            await handler.HandleAsync(webhook, context.RequestAborted);
            return Results.Ok();
        }).WithWebhook(source);

    /// <summary>
    /// Marks any endpoint (or group) as receiving webhooks from <paramref name="source"/>. Route handlers
    /// refuse to run if <c>UseJoistWebhooks()</c> didn't verify the request.
    /// </summary>
    public static TBuilder WithWebhook<TBuilder>(this TBuilder builder, string source)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        builder.WithMetadata(new WebhookMetadata(source));
        builder.AddEndpointFilter(WebhookGuard.Filter(source));
        return builder;
    }

    /// <summary>
    /// Maps endpoints to list, inspect, retry and delete dead-lettered webhooks:
    /// <c>GET {pattern}</c> (optionally <c>?source=</c>), <c>GET {pattern}/{id}</c>,
    /// <c>POST {pattern}/{id}/retry</c> and <c>DELETE {pattern}/{id}</c>. They expose webhook bodies:
    /// protect them, for example with <c>.RequireAuthorization("admin")</c>.
    /// </summary>
    public static RouteGroupBuilder MapWebhookDeadLetters(this IEndpointRouteBuilder endpoints, string pattern = "/webhooks/dead-letters")
    {
        var group = endpoints.MapGroup(pattern);
        group.MapGet("/", async (string? source, IWebhookDeadLetterStore store, CancellationToken ct) =>
            Results.Ok((await store.ListAsync(source, ct)).Select(DeadLetterView.From)));
        group.MapGet("/{id}", async (string id, IWebhookDeadLetterStore store, CancellationToken ct) =>
            await store.GetAsync(id, ct) is { } item ? Results.Ok(DeadLetterView.From(item)) : Results.NotFound());
        group.MapPost("/{id}/retry", async (string id, IWebhookDispatcher dispatcher, CancellationToken ct) =>
            await dispatcher.RetryDeadLetterAsync(id, ct) ? Results.Accepted() : Results.NotFound());
        group.MapDelete("/{id}", async (string id, IWebhookDeadLetterStore store, CancellationToken ct) =>
            await store.RemoveAsync(id, ct) ? Results.NoContent() : Results.NotFound());
        return group;
    }

    private sealed record DeadLetterView(
        string Id, string Source, string? Tenant, string? EventId, DateTimeOffset ReceivedAt, DateTimeOffset FailedAt,
        int Attempts, string? LastError, string? ContentType, string Body)
    {
        public static DeadLetterView From(WebhookDeadLetter d) => new(
            d.Id, d.Webhook.Source, d.Webhook.Tenant, d.Webhook.EventId, d.Webhook.ReceivedAt, d.FailedAt,
            d.Webhook.Attempts, d.Webhook.LastError, d.Webhook.ContentType, System.Text.Encoding.UTF8.GetString(d.Webhook.Body));
    }
}

/// <summary>Webhook service registration.</summary>
public static class JoistWebhookServiceExtensions
{
    /// <summary>
    /// Registers webhook receiving and its sources:
    /// <c>services.AddJoistWebhooks(w => w.AddStripe("stripe", secret).AddGitHub("github", secret))</c>.
    /// Duplicates are tracked in the idempotency store: in memory by default, or shared with
    /// <c>AddJoistRedisIdempotencyStore</c> or <c>AddJoistDistributedIdempotencyStore</c>.
    /// </summary>
    public static IServiceCollection AddJoistWebhooks(this IServiceCollection services, Action<WebhookBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(new WebhookBuilder(services));

        if (services.Any(d => d.ServiceType == typeof(WebhookReceiver)))
        {
            return services;
        }

        services.AddOptions<WebhookOptions>().ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<WebhookOptions>, WebhookOptionsValidator>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IIdempotencyStore>(sp => new InMemoryIdempotencyStore(sp.GetService<TimeProvider>()));
        services.TryAddSingleton<IWebhookQueue, InMemoryWebhookQueue>();
        services.TryAddSingleton<IWebhookDeadLetterStore, InMemoryWebhookDeadLetterStore>();
        services.AddSingleton<WebhookReceiver>();
        services.AddSingleton<IWebhookReceiver>(sp => sp.GetRequiredService<WebhookReceiver>());
        services.AddSingleton<WebhookDispatcher>();
        services.AddSingleton<IWebhookDispatcher>(sp => sp.GetRequiredService<WebhookDispatcher>());
        services.AddHostedService(sp => sp.GetRequiredService<WebhookDispatcher>());
        return services;
    }
}

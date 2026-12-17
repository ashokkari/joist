using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Joist.AspNetCore.Webhooks;

/// <summary>Endpoint metadata that marks an endpoint as receiving webhooks from a source.</summary>
public interface IWebhookMetadata
{
    /// <summary>The source name, as registered with <see cref="WebhookBuilder"/>.</summary>
    string Source { get; }
}

/// <summary>
/// Marks a controller or action as a webhook receiver: <c>[Webhook("stripe")]</c>. Requests are verified
/// by <c>UseJoistWebhooks()</c>; if that middleware is missing, the action refuses to run.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class WebhookAttribute : Attribute, IWebhookMetadata, IAsyncResourceFilter
{
    /// <summary>Creates the attribute.</summary>
    public WebhookAttribute(string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        Source = source;
    }

    /// <inheritdoc />
    public string Source { get; }

    /// <inheritdoc />
    public Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (context.HttpContext.GetWebhookEvent() is null)
        {
            WebhookGuard.LogUnverified(context.HttpContext, Source);
            context.Result = new StatusCodeResult(StatusCodes.Status500InternalServerError);
            return Task.CompletedTask;
        }

        return next();
    }
}

internal sealed record WebhookMetadata(string Source) : IWebhookMetadata;

/// <summary>Refuses to run a webhook endpoint that the middleware didn't verify.</summary>
internal static class WebhookGuard
{
    public static void LogUnverified(HttpContext context, string source) =>
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Joist.AspNetCore.Webhooks")
            .LogError("A request reached the '{Source}' webhook endpoint without being verified, so it was refused. Call app.UseJoistWebhooks() before the endpoints run.", source);

    public static IEndpointFilter Filter(string source) => new GuardFilter(source);

    private sealed class GuardFilter(string source) : IEndpointFilter
    {
        public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            if (context.HttpContext.GetWebhookEvent() is null)
            {
                LogUnverified(context.HttpContext, source);
                return ValueTask.FromResult<object?>(Results.StatusCode(StatusCodes.Status500InternalServerError));
            }

            return next(context);
        }
    }
}

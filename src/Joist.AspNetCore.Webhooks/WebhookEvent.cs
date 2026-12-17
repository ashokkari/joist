using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Joist.AspNetCore.Webhooks;

/// <summary>
/// A verified webhook. Minimal API handlers can take it as a parameter; controllers and middleware get
/// it with <see cref="WebhookHttpContextExtensions.GetWebhookEvent"/>.
/// </summary>
public sealed class WebhookEvent
{
    private static readonly JsonSerializerOptions s_web = new(JsonSerializerDefaults.Web);

    internal WebhookEvent(string source, string? tenant, string? eventId, WebhookRequest request, DateTimeOffset? timestamp, DateTimeOffset receivedAt, int attempt, bool background)
    {
        Source = source;
        Tenant = tenant;
        EventId = eventId;
        Request = request;
        Timestamp = timestamp;
        ReceivedAt = receivedAt;
        Attempt = attempt;
        IsBackground = background;
    }

    /// <summary>The source name.</summary>
    public string Source { get; }

    /// <summary>The tenant, if the source has one.</summary>
    public string? Tenant { get; }

    /// <summary>The provider's event or delivery id, if it sends one.</summary>
    public string? EventId { get; }

    /// <summary>The raw request.</summary>
    public WebhookRequest Request { get; }

    /// <summary>The signed timestamp, when the scheme has one.</summary>
    public DateTimeOffset? Timestamp { get; }

    /// <summary>When Joist received the request.</summary>
    public DateTimeOffset ReceivedAt { get; }

    /// <summary>1 for the first try; higher for background retries.</summary>
    public int Attempt { get; }

    /// <summary>True when the handler runs from the background queue rather than during the request.</summary>
    public bool IsBackground { get; }

    /// <summary>The body as text.</summary>
    public string Body => Request.BodyText;

    /// <summary>Deserializes the JSON body.</summary>
    public T? ReadJson<T>(JsonSerializerOptions? options = null) =>
        JsonSerializer.Deserialize<T>(Request.Body.Span, options ?? s_web);

    /// <summary>Minimal API parameter binding.</summary>
    public static ValueTask<WebhookEvent?> BindAsync(HttpContext context, ParameterInfo parameter) =>
        ValueTask.FromResult(context.Features.Get<WebhookEvent>());
}

/// <summary>Access to the verified webhook of a request.</summary>
public static class WebhookHttpContextExtensions
{
    /// <summary>The verified webhook, or null if this request isn't a verified webhook.</summary>
    public static WebhookEvent? GetWebhookEvent(this HttpContext context) => context.Features.Get<WebhookEvent>();
}

/// <summary>A class that handles webhooks, for <c>MapWebhook&lt;THandler&gt;</c>. It is created per request, with dependency injection.</summary>
public interface IWebhookHandler
{
    /// <summary>
    /// Handles a verified webhook. Return normally to acknowledge it; throw to have it retried (by the
    /// provider when inline, or by Joist in the background).
    /// </summary>
    Task HandleAsync(WebhookEvent webhook, CancellationToken cancellationToken);
}

using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Joist.AspNetCore.Webhooks;

/// <summary>
/// Verifies a webhook request by hand, for code that doesn't use <c>MapWebhook</c> or
/// <c>[Webhook]</c>, such as your own middleware. It checks the signature and timestamp only: duplicate
/// detection and background processing need the middleware.
/// </summary>
public interface IWebhookReceiver
{
    /// <summary>
    /// Reads the body and verifies it for <paramref name="source"/>. On success the event is also
    /// available from <see cref="WebhookHttpContextExtensions.GetWebhookEvent"/>, and the body can still
    /// be read by later code.
    /// </summary>
    Task<WebhookReceiveResult> ReceiveAsync(HttpContext context, string source);
}

/// <summary>The result of <see cref="IWebhookReceiver.ReceiveAsync"/>.</summary>
public sealed class WebhookReceiveResult
{
    internal WebhookReceiveResult(WebhookEvent? @event, WebhookFailureReason? reason, string? message)
    {
        Event = @event;
        FailureReason = reason;
        Message = message;
    }

    /// <summary>True when the request is a valid webhook.</summary>
    public bool Succeeded => Event is not null;

    /// <summary>The verified event.</summary>
    public WebhookEvent? Event { get; }

    /// <summary>Why it was rejected.</summary>
    public WebhookFailureReason? FailureReason { get; }

    /// <summary>A description of the failure, safe to log but not meant for the caller.</summary>
    public string? Message { get; }

    /// <summary>The status code to answer a rejected request with: 413 for a large body, otherwise 401.</summary>
    public int StatusCode => FailureReason switch
    {
        null => StatusCodes.Status200OK,
        WebhookFailureReason.BodyTooLarge => StatusCodes.Status413PayloadTooLarge,
        _ => StatusCodes.Status401Unauthorized,
    };
}

internal sealed class WebhookReceiver(IOptions<WebhookOptions> options, TimeProvider time, ILogger<WebhookReceiver> logger) : IWebhookReceiver
{
    private static readonly Meter s_meter = new("Joist.AspNetCore.Webhooks");
    internal static readonly Counter<long> Received = s_meter.CreateCounter<long>("joist.webhooks.received", description: "Webhook requests, by source and outcome.");
    internal static readonly Counter<long> Processed = s_meter.CreateCounter<long>("joist.webhooks.processed", description: "Handled webhook events, by source and outcome.");
    internal static readonly Histogram<double> Duration = s_meter.CreateHistogram<double>("joist.webhooks.duration", "ms", "How long webhook handlers take.");

    public Task<WebhookReceiveResult> ReceiveAsync(HttpContext context, string source)
    {
        if (!options.Value.Sources.TryGetValue(source, out var sourceOptions))
        {
            throw UnknownSource(source);
        }

        return ReceiveAsync(context, sourceOptions, attempt: 1, background: false);
    }

    internal static InvalidOperationException UnknownSource(string source) =>
        new($"No webhook source named '{source}' is registered. Add it with services.AddJoistWebhooks(w => w.Add...(\"{source}\", ...)).");

    internal async Task<WebhookReceiveResult> ReceiveAsync(HttpContext context, WebhookSourceOptions source, int attempt, bool background)
    {
        var opts = options.Value;
        var request = context.Request;
        var tenant = source.TenantSelector is { } selector ? selector(context) : context.GetRouteValue("tenant")?.ToString();

        var body = await ReadBodyAsync(request, opts.MaxBodySize, context.RequestAborted);
        if (body is null)
        {
            return await RejectAsync(context, source, tenant, WebhookFailureReason.BodyTooLarge, $"The body is larger than {opts.MaxBodySize} bytes.");
        }

        var url = source.PublicUrl?.Invoke(context) ?? new Uri(request.GetEncodedUrl());
        var webhookRequest = new WebhookRequest(request.Method, url, request.Headers, body, request.ContentType);

        var secrets = source.SecretResolver is { } resolver
            ? await resolver(new WebhookSecretContext(source.Name, tenant, context))
            : source.Secrets;

        var now = time.GetUtcNow();
        var result = source.Verifier.Verify(webhookRequest, secrets, now, source.Tolerance ?? opts.Tolerance);
        if (!result.Succeeded)
        {
            return await RejectAsync(context, source, tenant, result.FailureReason!.Value, result.Message ?? "Verification failed.");
        }

        var eventId = source.EventIdSelector is { } idSelector ? idSelector(webhookRequest) : source.Verifier.GetEventId(webhookRequest);
        var webhookEvent = new WebhookEvent(source.Name, tenant, eventId, webhookRequest, result.Timestamp, now, attempt, background);
        context.Features.Set(webhookEvent);
        return new WebhookReceiveResult(webhookEvent, null, null);
    }

    private async Task<WebhookReceiveResult> RejectAsync(HttpContext context, WebhookSourceOptions source, string? tenant, WebhookFailureReason reason, string message)
    {
        if (reason == WebhookFailureReason.NoSecret)
        {
            logger.LogError("Rejected a '{Source}' webhook (tenant {Tenant}): no signing secret is configured.", source.Name, tenant);
        }
        else
        {
            logger.LogWarning("Rejected a '{Source}' webhook (tenant {Tenant}): {Reason}. {Message}", source.Name, tenant, reason, message);
        }

        Received.Add(1, new("source", source.Name), new("outcome", "rejected"), new("reason", reason.ToString()));
        if (options.Value.Events.OnRejected is { } onRejected)
        {
            try
            {
                await onRejected(new WebhookRejection(source.Name, tenant, reason, message, context));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "OnRejected failed for a '{Source}' webhook.", source.Name);
            }
        }

        return new WebhookReceiveResult(null, reason, message);
    }

    /// <summary>Reads the whole body (or null if it's too large) and leaves a rewindable copy in place.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, long maxSize, CancellationToken ct)
    {
        if (request.ContentLength > maxSize)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxSize)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        var body = buffer.ToArray();
        request.Body = new MemoryStream(body, writable: false);
        return body;
    }
}

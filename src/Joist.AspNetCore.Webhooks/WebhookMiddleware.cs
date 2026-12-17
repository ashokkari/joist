using System.Diagnostics;
using System.Security.Cryptography;
using Joist.AspNetCore.Idempotency;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Joist.AspNetCore.Webhooks;

/// <summary>
/// Verifies requests to endpoints marked with <c>MapWebhook</c>, <c>.WithWebhook()</c> or
/// <see cref="WebhookAttribute"/>, acknowledges duplicates, and runs or queues the handler.
/// </summary>
internal sealed class WebhookMiddleware(
    RequestDelegate next,
    WebhookReceiver receiver,
    IIdempotencyStore store,
    IWebhookQueue queue,
    WebhookDispatcher dispatcher,
    IOptions<WebhookOptions> options,
    ILogger<WebhookMiddleware> logger)
{
    internal const string DuplicateHeader = "Webhook-Duplicate";

    public async Task InvokeAsync(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata.GetMetadata<IWebhookMetadata>();
        if (metadata is null || context.GetWebhookEvent() is not null)
        {
            await next(context);
            return;
        }

        var opts = options.Value;
        if (!opts.Sources.TryGetValue(metadata.Source, out var source))
        {
            throw WebhookReceiver.UnknownSource(metadata.Source);
        }

        var received = await receiver.ReceiveAsync(context, source, attempt: 1, background: false);
        if (!received.Succeeded)
        {
            await Results.Problem(statusCode: received.StatusCode, title: "Webhook rejected").ExecuteAsync(context);
            return;
        }

        var webhookEvent = received.Event!;
        var key = DeduplicationKey(opts, source, webhookEvent);
        var background = source.Processing == WebhookProcessing.Background;
        if (key is not null)
        {
            var fingerprint = Convert.ToHexString(SHA256.HashData(webhookEvent.Request.Body.Span));
            var claimFor = background ? opts.BackgroundProcessingTimeout : opts.ProcessingTimeout;
            var begin = await store.TryBeginAsync(key, fingerprint, claimFor, context.RequestAborted);
            if (begin.Status == IdempotencyStatus.InProgress)
            {
                WebhookReceiver.Received.Add(1, new("source", source.Name), new("outcome", "in_progress"));
                context.Response.Headers.RetryAfter = "30";
                await Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Webhook already being processed").ExecuteAsync(context);
                return;
            }

            if (begin.Status == IdempotencyStatus.Completed)
            {
                logger.LogInformation("Acknowledged a duplicate '{Source}' webhook {EventId} without handling it again.", source.Name, webhookEvent.EventId);
                WebhookReceiver.Received.Add(1, new("source", source.Name), new("outcome", "duplicate"));
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.Headers[DuplicateHeader] = "true";
                return;
            }
        }

        WebhookReceiver.Received.Add(1, new("source", source.Name), new("outcome", "accepted"));
        if (background)
        {
            await EnqueueAsync(context, source, webhookEvent, key);
            return;
        }

        await RunInlineAsync(context, source, webhookEvent, key, opts);
    }

    private async Task RunInlineAsync(HttpContext context, WebhookSourceOptions source, WebhookEvent webhookEvent, string? key, WebhookOptions opts)
    {
        var started = Stopwatch.GetTimestamp();
        var completed = false;
        try
        {
            await next(context);
            completed = context.Response.StatusCode < 500;
        }
        catch (Exception ex)
        {
            await dispatcher.ReportFailureAsync(webhookEvent, ex);
            throw;
        }
        finally
        {
            WebhookReceiver.Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, new KeyValuePair<string, object?>("source", source.Name));
            if (key is not null)
            {
                // Not tied to RequestAborted: the outcome must be recorded even if the provider hung up.
                if (completed)
                {
                    await store.CompleteAsync(key, Record(webhookEvent, context.Response.StatusCode), opts.DeduplicationWindow(source, webhookEvent), CancellationToken.None);
                }
                else
                {
                    await store.ReleaseAsync(key, CancellationToken.None);
                }
            }
        }

        if (completed)
        {
            await dispatcher.ReportSuccessAsync(webhookEvent);
        }
        else
        {
            await dispatcher.ReportFailureAsync(webhookEvent, null);
        }
    }

    private async Task EnqueueAsync(HttpContext context, WebhookSourceOptions source, WebhookEvent webhookEvent, string? key)
    {
        var pattern = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText
            ?? throw new InvalidOperationException("Background webhook processing needs a routed endpoint.");

        var queued = new QueuedWebhook
        {
            Id = Guid.NewGuid().ToString("N"),
            Source = source.Name,
            RoutePattern = pattern,
            Tenant = webhookEvent.Tenant,
            EventId = webhookEvent.EventId,
            DeduplicationKey = key,
            Method = context.Request.Method,
            Url = webhookEvent.Request.Url,
            PathBase = context.Request.PathBase,
            Headers = context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase),
            RouteValues = context.Request.RouteValues.ToDictionary(r => r.Key, r => r.Value?.ToString(), StringComparer.OrdinalIgnoreCase),
            ContentType = context.Request.ContentType,
            Body = webhookEvent.Request.Body.ToArray(),
            Timestamp = webhookEvent.Timestamp,
            ReceivedAt = webhookEvent.ReceivedAt,
        };

        dispatcher.Remember(queued, context.GetEndpoint()!);
        if (!await queue.TryEnqueueAsync(queued, context.RequestAborted))
        {
            if (key is not null)
            {
                await store.ReleaseAsync(key, CancellationToken.None);
            }

            logger.LogWarning("The webhook queue is full, so a '{Source}' webhook was refused with 503 for the provider to retry.", source.Name);
            context.Response.Headers.RetryAfter = "60";
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Webhook queue full").ExecuteAsync(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status202Accepted;
    }

    internal static string? DeduplicationKey(WebhookOptions opts, WebhookSourceOptions source, WebhookEvent webhookEvent)
    {
        var scope = $"{opts.KeyPrefix}{source.Name}:{webhookEvent.Tenant}:";
        if (source.Deduplicate && webhookEvent.EventId is { Length: > 0 } id)
        {
            return scope + "id:" + id;
        }

        if (!source.PreventReplay)
        {
            return null;
        }

        // No event id: the same signed request sent again is a replay. Hash what the signature covers.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, values) in webhookEvent.Request.Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (name.Contains("signature", StringComparison.OrdinalIgnoreCase) || name.Contains("timestamp", StringComparison.OrdinalIgnoreCase)
                || name.Contains("hmac", StringComparison.OrdinalIgnoreCase))
            {
                hash.AppendData(System.Text.Encoding.UTF8.GetBytes($"{name}:{values}\n"));
            }
        }

        hash.AppendData(webhookEvent.Request.Body.Span);
        return scope + "replay:" + Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static IdempotencyRecord Record(WebhookEvent webhookEvent, int statusCode) => new()
    {
        Fingerprint = Convert.ToHexString(SHA256.HashData(webhookEvent.Request.Body.Span)),
        StatusCode = statusCode,
    };
}

internal static class WebhookOptionsExtensions
{
    /// <summary>
    /// Event ids are remembered for the deduplication window. A replay key only needs to outlive the
    /// timestamp tolerance when the signature covers a timestamp, as older copies are rejected anyway.
    /// </summary>
    public static TimeSpan DeduplicationWindow(this WebhookOptions opts, WebhookSourceOptions source, WebhookEvent webhookEvent) =>
        webhookEvent.EventId is null && webhookEvent.Timestamp is not null
            ? (source.Tolerance ?? opts.Tolerance) * 2
            : opts.DeduplicationWindow;
}

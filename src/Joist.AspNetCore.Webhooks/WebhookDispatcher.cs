using System.Collections.Concurrent;
using System.Diagnostics;
using Joist.AspNetCore.Idempotency;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Joist.AspNetCore.Webhooks;

/// <summary>Retries dead-lettered webhooks.</summary>
public interface IWebhookDispatcher
{
    /// <summary>
    /// Queues a dead-lettered event for processing again, with a fresh set of attempts, and removes it
    /// from the dead-letter store. Returns false if no dead letter has this id.
    /// </summary>
    Task<bool> RetryDeadLetterAsync(string id, CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs queued webhooks in the background with retries, and records the outcome of every event.
/// </summary>
internal sealed class WebhookDispatcher(
    IServiceProvider services,
    IWebhookQueue queue,
    IWebhookDeadLetterStore deadLetters,
    IIdempotencyStore store,
    IOptions<WebhookOptions> options,
    TimeProvider time,
    ILogger<WebhookDispatcher> logger) : BackgroundService, IWebhookDispatcher
{
    private readonly ConcurrentDictionary<string, Endpoint> _endpoints = new(StringComparer.OrdinalIgnoreCase);

    public void Remember(QueuedWebhook webhook, Endpoint endpoint) => _endpoints.TryAdd(EndpointKey(webhook), endpoint);

    public async Task<bool> RetryDeadLetterAsync(string id, CancellationToken cancellationToken = default)
    {
        var deadLetter = await deadLetters.GetAsync(id, cancellationToken);
        if (deadLetter is null)
        {
            return false;
        }

        var webhook = deadLetter.Webhook;
        if (webhook.DeduplicationKey is { } key)
        {
            var begin = await store.TryBeginAsync(key, "", options.Value.BackgroundProcessingTimeout, cancellationToken);
            if (begin.Status != IdempotencyStatus.Started)
            {
                // Handled meanwhile (for example the provider redelivered it), or running now.
                await deadLetters.RemoveAsync(id, cancellationToken);
                return true;
            }
        }

        webhook.Attempts = 0;
        webhook.LastError = null;
        if (!await queue.TryEnqueueAsync(webhook, cancellationToken))
        {
            throw new InvalidOperationException("The webhook queue is full. Try again later.");
        }

        await deadLetters.RemoveAsync(id, cancellationToken);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, options.Value.BackgroundConcurrency),
            CancellationToken = stoppingToken,
        };

        try
        {
            await Parallel.ForEachAsync(queue.DequeueAllAsync(stoppingToken), parallel, (webhook, _) => new ValueTask(ProcessAsync(webhook, stoppingToken)));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProcessAsync(QueuedWebhook webhook, CancellationToken stoppingToken)
    {
        var opts = options.Value;
        if (!opts.Sources.TryGetValue(webhook.Source, out var source))
        {
            logger.LogError("A queued webhook belongs to the source '{Source}', which is no longer registered. It was dead-lettered.", webhook.Source);
            await DeadLetterAsync(webhook, null);
            return;
        }

        webhook.Attempts++;
        var request = new WebhookRequest(webhook.Method, webhook.Url, ToHeaders(webhook.Headers), webhook.Body, webhook.ContentType);
        var webhookEvent = new WebhookEvent(source.Name, webhook.Tenant, webhook.EventId, request, webhook.Timestamp, webhook.ReceivedAt, webhook.Attempts, background: true);

        Exception? error = null;
        var statusCode = 0;
        var started = Stopwatch.GetTimestamp();
        try
        {
            var endpoint = FindEndpoint(webhook) ?? throw new InvalidOperationException(
                $"No endpoint with the route '{webhook.RoutePattern}' handles the '{webhook.Source}' webhook source any more.");
            statusCode = await InvokeAsync(endpoint, webhook, webhookEvent, stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            error = ex;
        }
        finally
        {
            WebhookReceiver.Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, new KeyValuePair<string, object?>("source", source.Name));
        }

        if (error is null && statusCode < 500)
        {
            if (statusCode >= 400)
            {
                logger.LogWarning("The handler answered a background '{Source}' webhook {EventId} with {StatusCode}. It won't be retried.", source.Name, webhook.EventId, statusCode);
            }

            if (webhook.DeduplicationKey is { } key)
            {
                await store.CompleteAsync(key, WebhookMiddleware.Record(webhookEvent, statusCode), opts.DeduplicationWindow(source, webhookEvent), CancellationToken.None);
            }

            await ReportSuccessAsync(webhookEvent);
            return;
        }

        webhook.LastError = error?.ToString() ?? $"The handler returned {statusCode}.";
        await ReportFailureAsync(webhookEvent, error);
        if (webhook.Attempts >= Math.Max(1, source.MaxAttempts))
        {
            await DeadLetterAsync(webhook, source);
            return;
        }

        var delay = TimeSpan.FromTicks(Math.Min(source.MaxRetryDelay.Ticks, source.RetryDelay.Ticks * (1L << Math.Min(webhook.Attempts - 1, 20))));
        logger.LogWarning(error, "A '{Source}' webhook {EventId} failed on attempt {Attempt} of {MaxAttempts}; retrying in {Delay}.",
            source.Name, webhook.EventId, webhook.Attempts, source.MaxAttempts, delay);
        _ = RetryLaterAsync(webhook, delay, stoppingToken);
    }

    private async Task RetryLaterAsync(QueuedWebhook webhook, TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(delay, time, stoppingToken);
            if (!await queue.TryEnqueueAsync(webhook, stoppingToken))
            {
                await DeadLetterAsync(webhook, null);
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("The app stopped before a '{Source}' webhook {EventId} could be retried.", webhook.Source, webhook.EventId);
        }
    }

    private async Task<int> InvokeAsync(Endpoint endpoint, QueuedWebhook webhook, WebhookEvent webhookEvent, CancellationToken stoppingToken)
    {
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var request = context.Request;
        request.Method = webhook.Method;
        request.Scheme = webhook.Url.Scheme;
        request.Host = HostString.FromUriComponent(webhook.Url);
        request.PathBase = webhook.PathBase;
        var path = PathString.FromUriComponent(webhook.Url);
        request.Path = path.StartsWithSegments(request.PathBase, out var rest) ? rest : path;
        request.QueryString = QueryString.FromUriComponent(webhook.Url);
        request.ContentType = webhook.ContentType;
        foreach (var (name, values) in webhook.Headers)
        {
            request.Headers[name] = values;
        }

        request.Body = new MemoryStream(webhook.Body, writable: false);
        request.ContentLength = webhook.Body.Length;
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
        foreach (var (name, value) in webhook.RouteValues)
        {
            request.RouteValues[name] = value;
        }

        context.RequestAborted = stoppingToken;
        context.SetEndpoint(endpoint);
        context.Features.Set(webhookEvent);

        await (endpoint.RequestDelegate ?? throw new InvalidOperationException("The webhook endpoint has no request delegate."))(context);
        return context.Response.StatusCode;
    }

    private Endpoint? FindEndpoint(QueuedWebhook webhook)
    {
        if (_endpoints.TryGetValue(EndpointKey(webhook), out var endpoint))
        {
            return endpoint;
        }

        var found = services.GetService<EndpointDataSource>()?.Endpoints.OfType<RouteEndpoint>().FirstOrDefault(e =>
            e.RoutePattern.RawText == webhook.RoutePattern
            && string.Equals(e.Metadata.GetMetadata<IWebhookMetadata>()?.Source, webhook.Source, StringComparison.OrdinalIgnoreCase));
        if (found is not null)
        {
            _endpoints.TryAdd(EndpointKey(webhook), found);
        }

        return found;
    }

    private async Task DeadLetterAsync(QueuedWebhook webhook, WebhookSourceOptions? source)
    {
        var deadLetter = new WebhookDeadLetter { Webhook = webhook, FailedAt = time.GetUtcNow() };
        await deadLetters.AddAsync(deadLetter, CancellationToken.None);
        if (webhook.DeduplicationKey is { } key)
        {
            // Let a redelivery from the provider, or a retry, process it.
            await store.ReleaseAsync(key, CancellationToken.None);
        }

        logger.LogError("A '{Source}' webhook {EventId} failed {Attempts} times and was dead-lettered as {DeadLetterId}. Last error: {Error}",
            webhook.Source, webhook.EventId, webhook.Attempts, webhook.Id, webhook.LastError);
        WebhookReceiver.Processed.Add(1, new("source", webhook.Source), new("outcome", "dead_lettered"));
        await InvokeCallbackAsync(options.Value.Events.OnDeadLettered, deadLetter, "OnDeadLettered");
    }

    internal async Task ReportSuccessAsync(WebhookEvent webhookEvent)
    {
        WebhookReceiver.Processed.Add(1, new("source", webhookEvent.Source), new("outcome", "succeeded"));
        await InvokeCallbackAsync(options.Value.Events.OnProcessed, webhookEvent, "OnProcessed");
    }

    internal async Task ReportFailureAsync(WebhookEvent webhookEvent, Exception? error)
    {
        WebhookReceiver.Processed.Add(1, new("source", webhookEvent.Source), new("outcome", "failed"));
        if (options.Value.Events.OnFailed is { } onFailed)
        {
            try
            {
                await onFailed(webhookEvent, error);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "OnFailed failed for a '{Source}' webhook.", webhookEvent.Source);
            }
        }
    }

    private async Task InvokeCallbackAsync<T>(Func<T, Task>? callback, T argument, string name)
    {
        if (callback is null)
        {
            return;
        }

        try
        {
            await callback(argument);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Callback} failed.", name);
        }
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private static string EndpointKey(QueuedWebhook webhook) => webhook.Source + "\n" + webhook.RoutePattern;

    private static HeaderDictionary ToHeaders(Dictionary<string, string?[]> headers)
    {
        var result = new HeaderDictionary();
        foreach (var (name, values) in headers)
        {
            result[name] = values;
        }

        return result;
    }
}

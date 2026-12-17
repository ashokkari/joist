using Microsoft.AspNetCore.Http;

namespace Joist.AspNetCore.Webhooks;

/// <summary>Settings shared by every webhook source.</summary>
public sealed class WebhookOptions
{
    /// <summary>The configured sources, by name. Add them with <see cref="WebhookBuilder"/>.</summary>
    public Dictionary<string, WebhookSourceOptions> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How far a signed timestamp may be from the current time before the request is treated as a
    /// replay. Default 5 minutes, as Stripe, Slack and Standard Webhooks recommend.
    /// </summary>
    public TimeSpan Tolerance { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a processed event id is remembered, so a redelivery is acknowledged without running the
    /// handler again. Default 3 days, the longest automatic retry period of common providers (Stripe).
    /// </summary>
    public TimeSpan DeduplicationWindow { get; set; } = TimeSpan.FromDays(3);

    /// <summary>
    /// How long an event being handled inline holds its id. A redelivery in that time gets 409 and is
    /// retried later by the provider. Set it longer than your slowest handler. Default 5 minutes.
    /// </summary>
    public TimeSpan ProcessingTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long an event queued for background processing holds its id, including retries. Default 1 hour.
    /// </summary>
    public TimeSpan BackgroundProcessingTimeout { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The largest body accepted, in bytes; larger requests get 413. Default 1 MiB.</summary>
    public long MaxBodySize { get; set; } = 1024 * 1024;

    /// <summary>The prefix of deduplication keys in the store. Default <c>joist:webhook:</c>.</summary>
    public string KeyPrefix { get; set; } = "joist:webhook:";

    /// <summary>How many queued events are handled at once. Default 4.</summary>
    public int BackgroundConcurrency { get; set; } = 4;

    /// <summary>
    /// How many events may wait in the background queue. When it is full, new events get 503 so the
    /// provider retries them later. Default 10,000.
    /// </summary>
    public int BackgroundQueueCapacity { get; set; } = 10_000;

    /// <summary>How many dead letters the in-memory store keeps; the oldest are dropped first. Default 1,000.</summary>
    public int DeadLetterCapacity { get; set; } = 1_000;

    /// <summary>Callbacks for logging, metrics or alerts beyond what Joist records itself.</summary>
    public WebhookEvents Events { get; } = new();
}

/// <summary>How a verified webhook is handled.</summary>
public enum WebhookProcessing
{
    /// <summary>
    /// The handler runs during the request. Success returns its response; an exception or a 5xx
    /// response tells the provider to retry. This is the default, and it never loses an event.
    /// </summary>
    Inline,

    /// <summary>
    /// The event is queued and acknowledged with 202 at once, and the handler runs in the background with
    /// retries; events that keep failing go to the dead-letter store. Use it for slow handlers or
    /// providers with short timeouts. The default queue is in memory, so events still queued when the
    /// process stops are lost: see the README.
    /// </summary>
    Background,
}

/// <summary>Settings for one webhook source, such as a provider or partner.</summary>
public sealed class WebhookSourceOptions
{
    /// <summary>Creates options for a source.</summary>
    public WebhookSourceOptions(string name, IWebhookSignatureVerifier verifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        Verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
    }

    /// <summary>The source name endpoints refer to.</summary>
    public string Name { get; }

    /// <summary>Checks the signature.</summary>
    public IWebhookSignatureVerifier Verifier { get; set; }

    /// <summary>
    /// The signing secrets. Add the new secret next to the old one while rotating; any of them is accepted.
    /// </summary>
    public List<string> Secrets { get; } = [];

    /// <summary>
    /// Looks up the secrets per request, for example per tenant from a database or a secret store.
    /// Used instead of <see cref="Secrets"/> when set. Return an empty list for an unknown tenant.
    /// </summary>
    public Func<WebhookSecretContext, ValueTask<IReadOnlyList<string>>>? SecretResolver { get; set; }

    /// <summary>
    /// Finds the tenant of a request. Default: the <c>tenant</c> route value, if the route has one. The
    /// tenant is passed to <see cref="SecretResolver"/> and keeps tenants' event ids apart.
    /// </summary>
    public Func<HttpContext, string?>? TenantSelector { get; set; }

    /// <summary>Overrides <see cref="WebhookOptions.Tolerance"/> for this source.</summary>
    public TimeSpan? Tolerance { get; set; }

    /// <summary>Finds the event id, instead of the verifier's default.</summary>
    public Func<WebhookRequest, string?>? EventIdSelector { get; set; }

    /// <summary>Acknowledge redelivered events without running the handler again. Default true.</summary>
    public bool Deduplicate { get; set; } = true;

    /// <summary>
    /// For requests without an event id, reject an exact copy of a request already received (same
    /// signature, timestamp and body). Default true.
    /// </summary>
    public bool PreventReplay { get; set; } = true;

    /// <summary>Inline (default) or background processing.</summary>
    public WebhookProcessing Processing { get; set; } = WebhookProcessing.Inline;

    /// <summary>Background processing: how many times the handler is tried before the event is dead-lettered. Default 5.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>Background processing: the delay before the first retry, doubled for each later one. Default 2 seconds.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Background processing: the longest delay between retries. Default 5 minutes.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The public URL of the request, for signatures that cover it (Twilio) when the app runs behind a
    /// proxy and forwarded headers aren't configured.
    /// </summary>
    public Func<HttpContext, Uri>? PublicUrl { get; set; }
}

/// <summary>What <see cref="WebhookSourceOptions.SecretResolver"/> receives.</summary>
public sealed class WebhookSecretContext
{
    internal WebhookSecretContext(string source, string? tenant, HttpContext httpContext)
    {
        Source = source;
        Tenant = tenant;
        HttpContext = httpContext;
    }

    /// <summary>The source name.</summary>
    public string Source { get; }

    /// <summary>The tenant, if the source has one.</summary>
    public string? Tenant { get; }

    /// <summary>The request.</summary>
    public HttpContext HttpContext { get; }

    /// <summary>The request's services.</summary>
    public IServiceProvider Services => HttpContext.RequestServices;

    /// <summary>The request's cancellation token.</summary>
    public CancellationToken CancellationToken => HttpContext.RequestAborted;
}

/// <summary>Optional callbacks. Exceptions they throw are logged and otherwise ignored.</summary>
public sealed class WebhookEvents
{
    /// <summary>A request failed verification.</summary>
    public Func<WebhookRejection, Task>? OnRejected { get; set; }

    /// <summary>An event was handled successfully.</summary>
    public Func<WebhookEvent, Task>? OnProcessed { get; set; }

    /// <summary>The handler failed for an event (it may still be retried).</summary>
    public Func<WebhookEvent, Exception?, Task>? OnFailed { get; set; }

    /// <summary>A background event used up its attempts and went to the dead-letter store.</summary>
    public Func<WebhookDeadLetter, Task>? OnDeadLettered { get; set; }
}

/// <summary>A rejected webhook request.</summary>
public sealed record WebhookRejection(string Source, string? Tenant, WebhookFailureReason Reason, string Message, HttpContext HttpContext);

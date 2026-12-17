using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace Joist.AspNetCore.Webhooks;

/// <summary>
/// A verified webhook waiting for background processing. It holds only data, so a durable
/// <see cref="IWebhookQueue"/> can store it.
/// </summary>
public sealed class QueuedWebhook
{
    /// <summary>A unique id for this queued event.</summary>
    public required string Id { get; init; }

    /// <summary>The source name.</summary>
    public required string Source { get; init; }

    /// <summary>The route pattern of the endpoint that handles it.</summary>
    public required string RoutePattern { get; init; }

    /// <summary>The tenant, if any.</summary>
    public string? Tenant { get; init; }

    /// <summary>The provider's event id, if any.</summary>
    public string? EventId { get; init; }

    /// <summary>The deduplication key held while it is processed, if any.</summary>
    public string? DeduplicationKey { get; init; }

    /// <summary>The HTTP method.</summary>
    public required string Method { get; init; }

    /// <summary>The URL the provider called.</summary>
    public required Uri Url { get; init; }

    /// <summary>The path base of the original request.</summary>
    public string PathBase { get; init; } = "";

    /// <summary>The request headers.</summary>
    public required Dictionary<string, string?[]> Headers { get; init; }

    /// <summary>The route values of the original request.</summary>
    public Dictionary<string, string?> RouteValues { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The Content-Type.</summary>
    public string? ContentType { get; init; }

    /// <summary>The raw body.</summary>
    public required byte[] Body { get; init; }

    /// <summary>The signed timestamp, if any.</summary>
    public DateTimeOffset? Timestamp { get; init; }

    /// <summary>When the request was received.</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>How many times the handler has been tried.</summary>
    public int Attempts { get; set; }

    /// <summary>The last failure, if any.</summary>
    public string? LastError { get; set; }
}

/// <summary>
/// Holds webhooks for background processing. The default is in memory and bounded by
/// <see cref="WebhookOptions.BackgroundQueueCapacity"/>. Register your own implementation (for
/// example on a message broker) to keep queued events across restarts.
/// </summary>
public interface IWebhookQueue
{
    /// <summary>Adds an event. Returns false when the queue is full, so the provider is asked to retry.</summary>
    ValueTask<bool> TryEnqueueAsync(QueuedWebhook webhook, CancellationToken cancellationToken);

    /// <summary>Returns events as they arrive, until <paramref name="cancellationToken"/> is cancelled.</summary>
    IAsyncEnumerable<QueuedWebhook> DequeueAllAsync(CancellationToken cancellationToken);
}

internal sealed class InMemoryWebhookQueue(IOptions<WebhookOptions> options) : IWebhookQueue
{
    private readonly Channel<QueuedWebhook> _channel = Channel.CreateBounded<QueuedWebhook>(
        new BoundedChannelOptions(Math.Max(1, options.Value.BackgroundQueueCapacity)) { FullMode = BoundedChannelFullMode.Wait });

    public ValueTask<bool> TryEnqueueAsync(QueuedWebhook webhook, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_channel.Writer.TryWrite(webhook));

    public IAsyncEnumerable<QueuedWebhook> DequeueAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}

/// <summary>An event that failed every background attempt.</summary>
public sealed class WebhookDeadLetter
{
    /// <summary>The event, with its attempts and last error.</summary>
    public required QueuedWebhook Webhook { get; init; }

    /// <summary>When it was dead-lettered.</summary>
    public required DateTimeOffset FailedAt { get; init; }

    /// <summary>The id, the same as the queued event's.</summary>
    public string Id => Webhook.Id;
}

/// <summary>
/// Keeps events that failed every attempt, for inspection and retry (see <see cref="IWebhookDispatcher"/>
/// and <c>MapWebhookDeadLetters</c>). The default is in memory and bounded by
/// <see cref="WebhookOptions.DeadLetterCapacity"/>; register your own to keep them in a database.
/// </summary>
public interface IWebhookDeadLetterStore
{
    /// <summary>Stores a dead letter.</summary>
    Task AddAsync(WebhookDeadLetter deadLetter, CancellationToken cancellationToken = default);

    /// <summary>Lists dead letters, newest first.</summary>
    Task<IReadOnlyList<WebhookDeadLetter>> ListAsync(string? source = null, CancellationToken cancellationToken = default);

    /// <summary>Finds a dead letter by id.</summary>
    Task<WebhookDeadLetter?> GetAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Removes a dead letter. Returns false if it wasn't found.</summary>
    Task<bool> RemoveAsync(string id, CancellationToken cancellationToken = default);
}

internal sealed class InMemoryWebhookDeadLetterStore(IOptions<WebhookOptions> options) : IWebhookDeadLetterStore
{
    private readonly ConcurrentDictionary<string, WebhookDeadLetter> _items = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();

    public Task AddAsync(WebhookDeadLetter deadLetter, CancellationToken cancellationToken = default)
    {
        _items[deadLetter.Id] = deadLetter;
        _order.Enqueue(deadLetter.Id);
        while (_items.Count > Math.Max(1, options.Value.DeadLetterCapacity) && _order.TryDequeue(out var oldest))
        {
            _items.TryRemove(oldest, out _);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WebhookDeadLetter>> ListAsync(string? source = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WebhookDeadLetter>>(_items.Values
            .Where(d => source is null || string.Equals(d.Webhook.Source, source, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.FailedAt)
            .ToList());

    public Task<WebhookDeadLetter?> GetAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_items.TryGetValue(id, out var item) ? item : null);

    public Task<bool> RemoveAsync(string id, CancellationToken cancellationToken = default) =>
        Task.FromResult(_items.TryRemove(id, out _));
}

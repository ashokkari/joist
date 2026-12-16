namespace Joist.AspNetCore.Idempotency;

/// <summary>
/// Storage for idempotency keys. <see cref="TryBeginAsync"/> must be atomic for the strongest
/// guarantee: of two concurrent callers with the same key, exactly one may get
/// <see cref="IdempotencyStatus.Started"/>.
/// </summary>
public interface IIdempotencyStore
{
    /// <summary>Claims <paramref name="key"/>, or reports that it is in progress or completed.</summary>
    Task<IdempotencyBeginResult> TryBeginAsync(string key, string fingerprint, TimeSpan lockTimeout, CancellationToken cancellationToken = default);

    /// <summary>Stores the finished response for replay.</summary>
    Task CompleteAsync(string key, IdempotencyRecord record, TimeSpan expiration, CancellationToken cancellationToken = default);

    /// <summary>Frees a claimed key without storing a response (for example after a 5xx).</summary>
    Task ReleaseAsync(string key, CancellationToken cancellationToken = default);
}

/// <summary>Outcome of <see cref="IIdempotencyStore.TryBeginAsync"/>.</summary>
public enum IdempotencyStatus
{
    /// <summary>The caller now owns the key and should run the request.</summary>
    Started,

    /// <summary>Another request with this key is still running.</summary>
    InProgress,

    /// <summary>A response is stored and should be replayed.</summary>
    Completed,
}

/// <summary>Result of claiming a key.</summary>
public sealed class IdempotencyBeginResult
{
    private IdempotencyBeginResult(IdempotencyStatus status, IdempotencyRecord? record)
    {
        Status = status;
        Record = record;
    }

    /// <summary>What happened.</summary>
    public IdempotencyStatus Status { get; }

    /// <summary>The stored response when <see cref="Status"/> is <see cref="IdempotencyStatus.Completed"/>.</summary>
    public IdempotencyRecord? Record { get; }

    /// <summary>The key was claimed.</summary>
    public static IdempotencyBeginResult Started { get; } = new(IdempotencyStatus.Started, null);

    /// <summary>The key is held by a running request.</summary>
    public static IdempotencyBeginResult InProgress { get; } = new(IdempotencyStatus.InProgress, null);

    /// <summary>The key has a stored response.</summary>
    public static IdempotencyBeginResult Completed(IdempotencyRecord record) =>
        new(IdempotencyStatus.Completed, record ?? throw new ArgumentNullException(nameof(record)));
}

/// <summary>A stored response.</summary>
public sealed class IdempotencyRecord
{
    /// <summary>Hash of the original request, used to detect a key reused for a different request.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>Response status code.</summary>
    public int StatusCode { get; init; }

    /// <summary>Response Content-Type.</summary>
    public string? ContentType { get; init; }

    /// <summary>Replayed response headers.</summary>
    public Dictionary<string, string?[]> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Response body.</summary>
    public byte[] Body { get; init; } = [];
}

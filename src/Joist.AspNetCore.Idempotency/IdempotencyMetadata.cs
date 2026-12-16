namespace Joist.AspNetCore.Idempotency;

/// <summary>Endpoint metadata that turns on idempotency-key handling.</summary>
public interface IIdempotencyMetadata
{
    /// <summary>When true, requests without a key are rejected with 400.</summary>
    bool Required { get; }

    /// <summary>Overrides <see cref="IdempotencyOptions.Expiration"/> for this endpoint.</summary>
    TimeSpan? Expiration { get; }
}

/// <summary>Marks a controller or action as idempotent. Minimal APIs use <c>.WithIdempotency()</c>.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class IdempotentAttribute : Attribute, IIdempotencyMetadata
{
    /// <inheritdoc />
    public bool Required { get; set; }

    /// <summary>Replay window in seconds; 0 uses the global default.</summary>
    public int ExpirationSeconds { get; set; }

    TimeSpan? IIdempotencyMetadata.Expiration =>
        ExpirationSeconds > 0 ? TimeSpan.FromSeconds(ExpirationSeconds) : null;
}

internal sealed record IdempotencyMetadata(bool Required, TimeSpan? Expiration) : IIdempotencyMetadata;

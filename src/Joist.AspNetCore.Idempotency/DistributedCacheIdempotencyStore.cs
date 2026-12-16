using System.Text.Json;
using Joist.AspNetCore.Idempotency.Internal;
using Microsoft.Extensions.Caching.Distributed;

namespace Joist.AspNetCore.Idempotency;

/// <summary>
/// Store backed by any <see cref="IDistributedCache"/> (Redis, SQL Server, ...), so all instances
/// share keys. <see cref="IDistributedCache"/> has no atomic "set if absent", so two requests that
/// arrive at the same instant on different servers can both run. Implement
/// <see cref="IIdempotencyStore"/> with Redis <c>SET NX</c> if you need a strict guarantee.
/// </summary>
public sealed class DistributedCacheIdempotencyStore(IDistributedCache cache) : IIdempotencyStore
{
    private const string Prefix = "joist:idempotency:";

    /// <inheritdoc />
    public async Task<IdempotencyBeginResult> TryBeginAsync(string key, string fingerprint, TimeSpan lockTimeout, CancellationToken cancellationToken = default)
    {
        var existing = await cache.GetAsync(Prefix + key, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            var entry = JsonSerializer.Deserialize(existing, IdempotencyJsonContext.Default.StoredIdempotencyEntry);
            if (entry is not null)
            {
                return entry.Record is not null
                    ? IdempotencyBeginResult.Completed(entry.Record)
                    : IdempotencyBeginResult.InProgress;
            }
        }

        await SetAsync(key, new StoredIdempotencyEntry(), lockTimeout, cancellationToken).ConfigureAwait(false);
        return IdempotencyBeginResult.Started;
    }

    /// <inheritdoc />
    public Task CompleteAsync(string key, IdempotencyRecord record, TimeSpan expiration, CancellationToken cancellationToken = default) =>
        SetAsync(key, new StoredIdempotencyEntry { Record = record }, expiration, cancellationToken);

    /// <inheritdoc />
    public Task ReleaseAsync(string key, CancellationToken cancellationToken = default) =>
        cache.RemoveAsync(Prefix + key, cancellationToken);

    private Task SetAsync(string key, StoredIdempotencyEntry entry, TimeSpan ttl, CancellationToken cancellationToken) =>
        cache.SetAsync(
            Prefix + key,
            JsonSerializer.SerializeToUtf8Bytes(entry, IdempotencyJsonContext.Default.StoredIdempotencyEntry),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl },
            cancellationToken);
}

internal sealed class StoredIdempotencyEntry
{
    public IdempotencyRecord? Record { get; set; }
}

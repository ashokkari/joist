using System.Text.Json;
using Joist.AspNetCore.Idempotency.Redis.Internal;
using StackExchange.Redis;

namespace Joist.AspNetCore.Idempotency.Redis;

/// <summary>
/// Idempotency store on Redis. A key is claimed with one Lua script, so of any number of requests with the
/// same key, on any number of app instances, exactly one gets to run. The others get <c>409</c> while it
/// runs and the stored response afterwards.
/// </summary>
public sealed class RedisIdempotencyStore : IIdempotencyStore
{
    // Stored while a request runs. A stored response is JSON, which always starts with '{'.
    private const string Pending = "pending";

    // Claims the key unless it exists. Returns the existing value, or nil when the key was claimed.
    private const string BeginScript = """
        local value = redis.call('GET', KEYS[1])
        if value then
          return value
        end
        redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[2])
        return false
        """;

    // Every command runs through a script: the store then relies only on ScriptEvaluateAsync, which
    // StackExchange.Redis 2.x and 3.x share.
    private const string CompleteScript = "return redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[2])";

    // Frees a claimed key, but never deletes a stored response.
    private const string ReleaseScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then
          return redis.call('DEL', KEYS[1])
        end
        return 0
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisIdempotencyStoreOptions _options;

    /// <summary>Creates the store.</summary>
    /// <param name="redis">The Redis connection. Share one per app.</param>
    /// <param name="options">Key prefix and database; defaults if null.</param>
    public RedisIdempotencyStore(IConnectionMultiplexer redis, RedisIdempotencyStoreOptions? options = null)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _options = options ?? new RedisIdempotencyStoreOptions();
    }

    /// <inheritdoc />
    public async Task<IdempotencyBeginResult> TryBeginAsync(string key, string fingerprint, TimeSpan lockTimeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await Database.ScriptEvaluateAsync(
                BeginScript,
                [Key(key)],
                [Pending, Milliseconds(lockTimeout)])
            .ConfigureAwait(false);

        if (result.IsNull)
        {
            return IdempotencyBeginResult.Started;
        }

        var value = (string?)result;
        if (value == Pending)
        {
            return IdempotencyBeginResult.InProgress;
        }

        var record = JsonSerializer.Deserialize(value!, RedisIdempotencyJsonContext.Default.IdempotencyRecord)
            ?? throw new InvalidOperationException($"The stored idempotency record for '{key}' is empty.");

        // JSON doesn't keep the dictionary's comparer; header names are case-insensitive.
        return IdempotencyBeginResult.Completed(new IdempotencyRecord
        {
            Fingerprint = record.Fingerprint,
            StatusCode = record.StatusCode,
            ContentType = record.ContentType,
            Headers = new Dictionary<string, string?[]>(record.Headers, StringComparer.OrdinalIgnoreCase),
            Body = record.Body,
        });
    }

    /// <inheritdoc />
    public Task CompleteAsync(string key, IdempotencyRecord record, TimeSpan expiration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var json = JsonSerializer.Serialize(record, RedisIdempotencyJsonContext.Default.IdempotencyRecord);
        return Database.ScriptEvaluateAsync(CompleteScript, [Key(key)], [json, Milliseconds(expiration)]);
    }

    /// <inheritdoc />
    public Task ReleaseAsync(string key, CancellationToken cancellationToken = default) =>
        Database.ScriptEvaluateAsync(ReleaseScript, [Key(key)], [Pending]);

    private IDatabase Database => _redis.GetDatabase(_options.Database);

    private RedisKey Key(string key) => _options.KeyPrefix + key;

    private static long Milliseconds(TimeSpan value) => Math.Max(1, (long)Math.Ceiling(value.TotalMilliseconds));
}

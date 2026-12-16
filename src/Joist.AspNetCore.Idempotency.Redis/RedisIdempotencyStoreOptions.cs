namespace Joist.AspNetCore.Idempotency.Redis;

/// <summary>Options for <see cref="RedisIdempotencyStore"/>.</summary>
public sealed class RedisIdempotencyStoreOptions
{
    /// <summary>Prepended to every Redis key. Change it to keep several apps apart in one database.</summary>
    public string KeyPrefix { get; set; } = "joist:idempotency:";

    /// <summary>The Redis database number; -1 uses the connection's default.</summary>
    public int Database { get; set; } = -1;
}

namespace Joist.AI.Budgets.Redis;

/// <summary>Options for <see cref="RedisAIUsageStore"/>.</summary>
public sealed class RedisAIUsageStoreOptions
{
    /// <summary>
    /// Prepended to every Redis key. The default contains a hash tag, <c>{joist-ai}</c>, which puts every
    /// budget counter and reservation record in one Redis Cluster slot: a call's budgets (total, tenant, user,
    /// feature, model) are reserved in one atomic script, and Redis Cluster runs a script only on keys of one
    /// slot. So on a cluster all budget traffic goes to one shard, which keeps every limit exact. If you change
    /// the prefix, keep a hash tag when you use Redis Cluster; the store refuses a prefix without one there.
    /// </summary>
    public string KeyPrefix { get; set; } = "{joist-ai}:";

    /// <summary>The Redis database number; -1 uses the connection's default.</summary>
    public int Database { get; set; } = -1;

    /// <summary>
    /// How long a reservation's record is kept after it is settled or expires, so a retried reservation, a
    /// repeated commit or release, or a late commit from a call that outlived its reservation is handled once.
    /// Each record is a few hundred bytes, so this bounds the store's memory: about calls per hour times this.
    /// Default: 1 hour.
    /// </summary>
    public TimeSpan ReservationRetention { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The most expired reservations released per script run, so one run never blocks Redis for long. Default: 100.</summary>
    public int MaxRecoveredPerRun { get; set; } = 100;
}

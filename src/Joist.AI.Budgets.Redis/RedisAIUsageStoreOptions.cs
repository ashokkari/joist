namespace Joist.AI.Budgets.Redis;

/// <summary>Options for <see cref="RedisAIUsageStore"/>.</summary>
public sealed class RedisAIUsageStoreOptions
{
    /// <summary>
    /// Prepended to every Redis key. The default contains a hash tag, <c>{joist-ai}</c>, which puts every
    /// budget counter in one Redis Cluster slot: a call's budgets (total, tenant and user) are reserved
    /// in one atomic script, and Redis Cluster runs a script only on keys of one slot. If you change it,
    /// keep a hash tag when you use Redis Cluster.
    /// </summary>
    public string KeyPrefix { get; set; } = "{joist-ai}:";

    /// <summary>The Redis database number; -1 uses the connection's default.</summary>
    public int Database { get; set; } = -1;
}

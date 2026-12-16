using StackExchange.Redis;

namespace Joist.Tests.Redis;

/// <summary>
/// The Redis server for the Redis store tests, named by the <c>JOIST_TEST_REDIS</c> environment variable
/// (for example <c>localhost:6379</c>). Without it the tests are skipped, so they never write to a Redis
/// that happens to be running locally for something else. Set <c>JOIST_TEST_REDIS_REQUIRED=1</c> (as CI does)
/// to fail instead of skipping.
/// </summary>
internal static class RedisTestServer
{
    public static string? Configuration { get; } = Environment.GetEnvironmentVariable("JOIST_TEST_REDIS");

    public static bool Required { get; } = Environment.GetEnvironmentVariable("JOIST_TEST_REDIS_REQUIRED") == "1";

    private static readonly Lazy<string?> UnavailableReason = new(() =>
    {
        if (string.IsNullOrWhiteSpace(Configuration))
        {
            return "Set JOIST_TEST_REDIS (for example localhost:6379) to run the Redis store tests.";
        }

        try
        {
            using var redis = Connect();
            redis.GetDatabase().Ping();
            return null;
        }
        catch (Exception ex)
        {
            return $"Redis at '{Configuration}' is unreachable: {ex.Message}";
        }
    });

    public static string? Unavailable => Required ? null : UnavailableReason.Value;

    /// <summary>A new connection, as a separate app instance would have.</summary>
    public static ConnectionMultiplexer Connect() =>
        ConnectionMultiplexer.Connect(Configuration ?? throw new InvalidOperationException("JOIST_TEST_REDIS isn't set."));

    /// <summary>A key prefix no other test run uses.</summary>
    public static string UniquePrefix(string name) => $"joist-test:{name}:{Guid.NewGuid():N}:";
}

/// <summary>A test that needs the Redis server; skipped when there is none.</summary>
internal sealed class RedisFactAttribute : FactAttribute
{
    public RedisFactAttribute()
    {
        if (RedisTestServer.Unavailable is { } reason)
        {
            Skip = reason;
        }
    }
}

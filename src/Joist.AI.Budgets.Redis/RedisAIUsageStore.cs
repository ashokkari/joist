using System.Globalization;
using StackExchange.Redis;

namespace Joist.AI.Budgets.Redis;

/// <summary>
/// Budget counters in Redis, shared by every app instance. A reservation checks and reserves every budget
/// of a call (total, tenant and user) in one Lua script, so concurrent calls on any number of servers can't
/// together go over a limit. Each counter expires in Redis when its day or month ends.
/// </summary>
/// <remarks>
/// Amounts are stored as whole billionths of a currency unit (0.000000001), which keeps cost sums exact.
/// Redis Cluster: see <see cref="RedisAIUsageStoreOptions.KeyPrefix"/>.
/// </remarks>
public sealed class RedisAIUsageStore : IAIUsageStore
{
    private const decimal UnitsPerCurrency = 1_000_000_000m;

    // ARGV[1]: amount. For key i: ARGV[2i] its limit, ARGV[2i+1] when it expires (Unix ms).
    // Returns {0} when reserved, or {i, spent, reserved} for the first key without room.
    private const string ReserveScript = """
        local amount = tonumber(ARGV[1])
        for i, key in ipairs(KEYS) do
          local balance = redis.call('HMGET', key, 's', 'r')
          local spent = balance[1] or '0'
          local reserved = balance[2] or '0'
          if tonumber(spent) + tonumber(reserved) + amount > tonumber(ARGV[2 * i]) then
            return {i, spent, reserved}
          end
        end
        for i, key in ipairs(KEYS) do
          redis.call('HINCRBY', key, 'r', ARGV[1])
          redis.call('PEXPIREAT', key, ARGV[2 * i + 1])
        end
        return {0}
        """;

    // ARGV[1]: minus the reserved amount. ARGV[2]: the amount spent. ARGV[2+i]: when key i expires (Unix ms).
    private const string SettleScript = """
        for i, key in ipairs(KEYS) do
          if redis.call('HINCRBY', key, 'r', ARGV[1]) < 0 then
            redis.call('HSET', key, 'r', 0)
          end
          if ARGV[2] ~= '0' then
            redis.call('HINCRBY', key, 's', ARGV[2])
          end
          redis.call('PEXPIREAT', key, ARGV[2 + i])
        end
        return 0
        """;

    private const string BalanceScript = "return redis.call('HMGET', KEYS[1], 's', 'r')";

    private const string FlagScript = """
        if redis.call('SET', KEYS[1], '1', 'NX', 'PX', ARGV[1]) then
          return 1
        end
        return 0
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisAIUsageStoreOptions _options;
    private readonly TimeProvider _time;

    /// <summary>Creates the store.</summary>
    /// <param name="redis">The Redis connection. Share one per app.</param>
    /// <param name="options">Key prefix and database; defaults if null.</param>
    /// <param name="timeProvider">The clock; the system clock if null.</param>
    public RedisAIUsageStore(IConnectionMultiplexer redis, RedisAIUsageStoreOptions? options = null, TimeProvider? timeProvider = null)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _options = options ?? new RedisAIUsageStoreOptions();
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<AIBudgetReservation> TryReserveAsync(IReadOnlyList<AIBudgetCheck> checks, decimal amount, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checks);
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        cancellationToken.ThrowIfCancellationRequested();
        if (checks.Count == 0)
        {
            return AIBudgetReservation.Accepted(checks, amount);
        }

        var args = new RedisValue[1 + 2 * checks.Count];
        args[0] = ToUnits(amount);
        for (var i = 0; i < checks.Count; i++)
        {
            args[1 + 2 * i] = ToUnits(checks[i].Limit);
            args[2 + 2 * i] = checks[i].ResetsAt.ToUnixTimeMilliseconds();
        }

        var result = (RedisResult[])(await Database.ScriptEvaluateAsync(ReserveScript, Keys(checks), args).ConfigureAwait(false))!;
        var rejected = (int)result[0];
        if (rejected == 0)
        {
            return AIBudgetReservation.Accepted(checks, amount);
        }

        var balance = new AIBudgetBalance(FromUnits(result[1]), FromUnits(result[2]));
        return AIBudgetReservation.Rejected(checks, amount, checks[rejected - 1], balance);
    }

    /// <inheritdoc />
    public ValueTask CommitAsync(AIBudgetReservation reservation, decimal actualAmount, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(actualAmount);
        return SettleAsync(reservation, actualAmount);
    }

    /// <inheritdoc />
    public ValueTask ReleaseAsync(AIBudgetReservation reservation, CancellationToken cancellationToken = default) =>
        SettleAsync(reservation, 0);

    /// <inheritdoc />
    public async ValueTask<AIBudgetBalance> GetBalanceAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        var result = (RedisResult[])(await Database.ScriptEvaluateAsync(BalanceScript, [Key(key)]).ConfigureAwait(false))!;
        return new AIBudgetBalance(FromUnits(result[0]), FromUnits(result[1]));
    }

    /// <inheritdoc />
    public async ValueTask<bool> TrySetFlagAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        var ttl = (long)Math.Ceiling((expiresAt - _time.GetUtcNow()).TotalMilliseconds);
        if (ttl <= 0)
        {
            // Already expired: nothing to keep, and the caller may act (as with the in-memory store).
            return true;
        }

        var result = await Database.ScriptEvaluateAsync(FlagScript, [Key(key)], [ttl]).ConfigureAwait(false);
        return (int)result == 1;
    }

    private async ValueTask SettleAsync(AIBudgetReservation reservation, decimal actualAmount)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        if (!reservation.Succeeded || reservation.Checks.Count == 0)
        {
            return;
        }

        var checks = reservation.Checks;
        var args = new RedisValue[2 + checks.Count];
        args[0] = -ToUnits(reservation.Amount);
        args[1] = ToUnits(actualAmount);
        for (var i = 0; i < checks.Count; i++)
        {
            args[2 + i] = checks[i].ResetsAt.ToUnixTimeMilliseconds();
        }

        // Not cancellable: the call has happened, and its cost must be recorded.
        await Database.ScriptEvaluateAsync(SettleScript, Keys(checks), args).ConfigureAwait(false);
    }

    private IDatabase Database => _redis.GetDatabase(_options.Database);

    private RedisKey Key(string key) => _options.KeyPrefix + key;

    private RedisKey[] Keys(IReadOnlyList<AIBudgetCheck> checks)
    {
        var keys = new RedisKey[checks.Count];
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = Key(checks[i].Key);
        }

        return keys;
    }

    // Limits too large to store are treated as no limit.
    internal static long ToUnits(decimal amount) =>
        amount >= long.MaxValue / UnitsPerCurrency
            ? long.MaxValue
            : (long)decimal.Round(amount * UnitsPerCurrency, MidpointRounding.AwayFromZero);

    private static decimal FromUnits(RedisResult value) =>
        value.IsNull ? 0 : long.Parse((string)value!, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) / UnitsPerCurrency;
}

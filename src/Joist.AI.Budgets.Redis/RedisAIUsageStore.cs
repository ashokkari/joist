using System.Globalization;
using StackExchange.Redis;

namespace Joist.AI.Budgets.Redis;

/// <summary>
/// Budget counters in Redis, shared by every app instance. A reservation checks and reserves every budget
/// of a call (total, tenant, user, feature, model...) in one Lua script, so concurrent calls on any number of
/// servers can't together go over a limit. Each counter expires in Redis when its period ends.
/// </summary>
/// <remarks>
/// <para>
/// Each reservation is recorded under its ID with its expiry. Reserving again with the same ID is a no-op, and
/// so is committing or releasing twice. Reservations of calls that never end (a crashed instance) are released by
/// <see cref="RecoverExpiredReservationsAsync"/>, which the budget engine calls regularly.
/// </para>
/// <para>
/// Amounts are stored as whole billionths of a currency unit (0.000000001), which keeps cost sums exact.
/// Redis Cluster: see <see cref="RedisAIUsageStoreOptions.KeyPrefix"/>.
/// </para>
/// </remarks>
public sealed class RedisAIUsageStore : IAIUsageStore
{
    private const decimal UnitsPerCurrency = 1_000_000_000m;

    // KEYS[1]: the reservation index. KEYS[2]: the reservation record. KEYS[3..]: the counters.
    // ARGV[1]: amount. ARGV[2]: when the reservation expires (Unix ms, 0 = never). ARGV[3]: how long to keep the record (ms).
    // For counter n (KEYS[n + 2]): ARGV[2n + 2] its limit, ARGV[2n + 3] when it expires (Unix ms, 0 = never).
    // Returns {0} when reserved (or already reserved with this ID), or {n, spent, reserved, top-up} for the first counter without room.
    private const string ReserveScript = """
        if redis.call('EXISTS', KEYS[2]) == 1 then
          return {0}
        end
        local amount = tonumber(ARGV[1])
        for i = 3, #KEYS do
          local n = i - 2
          local b = redis.call('HMGET', KEYS[i], 's', 'r', 't')
          local s, r, t = b[1] or '0', b[2] or '0', b[3] or '0'
          if tonumber(s) + tonumber(r) + amount > tonumber(ARGV[2 * n + 2]) + tonumber(t) then
            return {n, s, r, t}
          end
        end
        local names = {}
        for i = 3, #KEYS do
          local n = i - 2
          redis.call('HINCRBY', KEYS[i], 'r', ARGV[1])
          if ARGV[2 * n + 3] ~= '0' then
            redis.call('PEXPIREAT', KEYS[i], ARGV[2 * n + 3])
          end
          names[#names + 1] = KEYS[i]
        end
        redis.call('HSET', KEYS[2], 'a', ARGV[1], 'st', 'r', 'k', table.concat(names, '\n'))
        redis.call('PEXPIRE', KEYS[2], ARGV[3])
        if ARGV[2] ~= '0' then
          redis.call('ZADD', KEYS[1], ARGV[2], KEYS[2])
        end
        return {0}
        """;

    // KEYS as for ReserveScript. ARGV[1]: amount spent. ARGV[2]: how long to keep the record (ms).
    // ARGV[3]: '1' to commit, '0' to release. For counter n: ARGV[n + 3] when it expires (Unix ms, 0 = never).
    // An active reservation is released and the cost added; an expired one only adds the cost; a settled one
    // does nothing; an unknown one only adds the cost. Returns 1 when something changed.
    private const string SettleScript = """
        local st = redis.call('HGET', KEYS[2], 'st')
        if st == 's' then
          return 0
        end
        local release = 0
        if st == 'r' then
          release = tonumber(redis.call('HGET', KEYS[2], 'a'))
        end
        local spent = ARGV[3] == '1' and ARGV[1] or '0'
        for i = 3, #KEYS do
          local touched = false
          if release > 0 and redis.call('EXISTS', KEYS[i]) == 1 then
            if redis.call('HINCRBY', KEYS[i], 'r', -release) < 0 then
              redis.call('HSET', KEYS[i], 'r', 0)
            end
            touched = true
          end
          if spent ~= '0' then
            redis.call('HINCRBY', KEYS[i], 's', spent)
            touched = true
          end
          if touched and ARGV[i + 1] ~= '0' then
            redis.call('PEXPIREAT', KEYS[i], ARGV[i + 1])
          end
        end
        redis.call('ZREM', KEYS[1], KEYS[2])
        redis.call('HSET', KEYS[2], 'st', 's')
        redis.call('PEXPIRE', KEYS[2], ARGV[2])
        return 1
        """;

    // KEYS[1]: the reservation index. ARGV[1]: now (Unix ms). ARGV[2]: the most to release. ARGV[3]: how long to keep records (ms).
    // The records and counters it touches share the index's hash tag, so they are in its cluster slot.
    private const string RecoverScript = """
        local due = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', ARGV[1], 'LIMIT', 0, ARGV[2])
        local released = 0
        for _, record in ipairs(due) do
          redis.call('ZREM', KEYS[1], record)
          local h = redis.call('HMGET', record, 'st', 'a', 'k')
          if h[1] == 'r' then
            local amount = tonumber(h[2])
            for key in string.gmatch(h[3], '[^\n]+') do
              if redis.call('EXISTS', key) == 1 and redis.call('HINCRBY', key, 'r', -amount) < 0 then
                redis.call('HSET', key, 'r', 0)
              end
            end
            redis.call('HSET', record, 'st', 'x')
            redis.call('PEXPIRE', record, ARGV[3])
            released = released + 1
          end
        end
        return released
        """;

    // KEYS[1]: the counter. KEYS[2] (optional): the operation's marker. ARGV[1]: amount. ARGV[2]: when the
    // counter expires (Unix ms, 0 = never). ARGV[3]: how long to keep the marker (ms).
    private const string TopUpScript = """
        if #KEYS > 1 and not redis.call('SET', KEYS[2], '1', 'NX', 'PX', ARGV[3]) then
          return 0
        end
        redis.call('HINCRBY', KEYS[1], 't', ARGV[1])
        if ARGV[2] ~= '0' then
          redis.call('PEXPIREAT', KEYS[1], ARGV[2])
        end
        return 1
        """;

    private const string BalanceScript = "return redis.call('HMGET', KEYS[1], 's', 'r', 't')";

    private const string FlagScript = """
        if redis.call('SET', KEYS[1], '1', 'NX', 'PX', ARGV[1]) then
          return 1
        end
        return 0
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisAIUsageStoreOptions _options;
    private readonly TimeProvider _time;
    private int _clusterChecked;

    /// <summary>Creates the store.</summary>
    /// <param name="redis">The Redis connection. Share one per app.</param>
    /// <param name="options">Key prefix and database; defaults if null.</param>
    /// <param name="timeProvider">The clock; the system clock if null.</param>
    public RedisAIUsageStore(IConnectionMultiplexer redis, RedisAIUsageStoreOptions? options = null, TimeProvider? timeProvider = null)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _options = options ?? new RedisAIUsageStoreOptions();
        _time = timeProvider ?? TimeProvider.System;
        ArgumentException.ThrowIfNullOrEmpty(_options.KeyPrefix, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxRecoveredPerRun, nameof(options));
        if (_options.ReservationRetention <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ReservationRetention must be positive.");
        }
    }

    /// <inheritdoc />
    public ValueTask<AIBudgetReservation> TryReserveAsync(IReadOnlyList<AIBudgetCheck> checks, decimal amount, CancellationToken cancellationToken = default) =>
        TryReserveAsync(new AIBudgetReservationRequest(checks, amount), cancellationToken);

    /// <inheritdoc />
    public async ValueTask<AIBudgetReservation> TryReserveAsync(AIBudgetReservationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Checks);
        ArgumentOutOfRangeException.ThrowIfNegative(request.Amount);
        cancellationToken.ThrowIfCancellationRequested();
        var checks = request.Checks;
        if (checks.Count == 0)
        {
            return AIBudgetReservation.Accepted(request);
        }

        EnsureClusterSafe();
        var now = _time.GetUtcNow();
        var args = new RedisValue[3 + 2 * checks.Count];
        args[0] = ToUnits(request.Amount);
        args[1] = request.ExpiresAt is { } expiresAt ? Math.Max(1, expiresAt.ToUnixTimeMilliseconds()) : 0;
        args[2] = RecordTtl(request.ExpiresAt, now);
        for (var i = 0; i < checks.Count; i++)
        {
            args[3 + 2 * i] = ToUnits(checks[i].Limit);
            args[4 + 2 * i] = ExpiryMs(checks[i].ResetsAt);
        }

        var result = (RedisResult[])(await Database.ScriptEvaluateAsync(ReserveScript, Keys(request.Id, checks), args).ConfigureAwait(false))!;
        var rejected = (int)result[0];
        if (rejected == 0)
        {
            return AIBudgetReservation.Accepted(request);
        }

        var balance = new AIBudgetBalance(FromUnits(result[1]), FromUnits(result[2])) { TopUp = FromUnits(result[3]) };
        return AIBudgetReservation.Rejected(request, checks[rejected - 1], balance);
    }

    /// <inheritdoc />
    public ValueTask CommitAsync(AIBudgetReservation reservation, decimal actualAmount, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(actualAmount);
        return SettleAsync(reservation, actualAmount, commit: true);
    }

    /// <inheritdoc />
    public ValueTask ReleaseAsync(AIBudgetReservation reservation, CancellationToken cancellationToken = default) =>
        SettleAsync(reservation, 0, commit: false);

    /// <inheritdoc />
    public async ValueTask<AIBudgetBalance> GetBalanceAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        var result = (RedisResult[])(await Database.ScriptEvaluateAsync(BalanceScript, [Key(key)]).ConfigureAwait(false))!;
        return new AIBudgetBalance(FromUnits(result[0]), FromUnits(result[1])) { TopUp = FromUnits(result[2]) };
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

    /// <inheritdoc />
    public async ValueTask<int> RecoverExpiredReservationsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var total = 0;
        while (true)
        {
            var released = (int)await Database.ScriptEvaluateAsync(
                RecoverScript, [Key(IndexKey)], [now, _options.MaxRecoveredPerRun, RetentionMs]).ConfigureAwait(false);
            total += released;
            if (released < _options.MaxRecoveredPerRun || cancellationToken.IsCancellationRequested)
            {
                return total;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> AddTopUpAsync(string key, decimal amount, DateTimeOffset expiresAt, string? operationId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        cancellationToken.ThrowIfCancellationRequested();
        RedisKey[] keys = operationId is null ? [Key(key)] : [Key(key), Key(key + ":topup:" + operationId)];
        var markerTtl = expiresAt == AIBudgetCheck.Never
            ? (long)TimeSpan.FromDays(3650).TotalMilliseconds
            : Math.Max(1, (long)Math.Ceiling((expiresAt - _time.GetUtcNow()).TotalMilliseconds));
        var result = await Database.ScriptEvaluateAsync(TopUpScript, keys, [ToUnits(amount), ExpiryMs(expiresAt), markerTtl]).ConfigureAwait(false);
        return (int)result == 1;
    }

    private async ValueTask SettleAsync(AIBudgetReservation reservation, decimal actualAmount, bool commit)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        if (!reservation.Succeeded || reservation.Checks.Count == 0)
        {
            return;
        }

        var checks = reservation.Checks;
        var args = new RedisValue[3 + checks.Count];
        args[0] = ToUnits(actualAmount);
        args[1] = RetentionMs;
        args[2] = commit ? "1" : "0";
        for (var i = 0; i < checks.Count; i++)
        {
            args[3 + i] = ExpiryMs(checks[i].ResetsAt);
        }

        // Not cancellable: the call has happened, and its cost must be recorded.
        await Database.ScriptEvaluateAsync(SettleScript, Keys(reservation.Id, checks), args).ConfigureAwait(false);
    }

    private const string IndexKey = "reservations";

    private IDatabase Database => _redis.GetDatabase(_options.Database);

    private RedisKey Key(string key) => _options.KeyPrefix + key;

    private RedisKey[] Keys(string reservationId, IReadOnlyList<AIBudgetCheck> checks)
    {
        var keys = new RedisKey[2 + checks.Count];
        keys[0] = Key(IndexKey);
        keys[1] = Key("reservation:" + reservationId);
        for (var i = 0; i < checks.Count; i++)
        {
            keys[2 + i] = Key(checks[i].Key);
        }

        return keys;
    }

    // A script runs on keys of one cluster slot only, and the reservation scripts reach records by name, so the
    // prefix must hold a hash tag on Redis Cluster.
    private void EnsureClusterSafe()
    {
        if (Volatile.Read(ref _clusterChecked) == 1)
        {
            return;
        }

        var prefix = _options.KeyPrefix;
        var open = prefix.IndexOf('{', StringComparison.Ordinal);
        var hasHashTag = open >= 0 && prefix.IndexOf('}', open + 1) > open + 1;
        if (!hasHashTag)
        {
            foreach (var endpoint in _redis.GetEndPoints())
            {
                if (_redis.GetServer(endpoint).ServerType == ServerType.Cluster)
                {
                    throw new InvalidOperationException(
                        $"RedisAIUsageStore's KeyPrefix '{prefix}' has no hash tag, so on Redis Cluster a call's budgets could land in different slots " +
                        "and couldn't be reserved together. Use a prefix with a hash tag, such as the default \"{joist-ai}:\".");
                }
            }
        }

        Volatile.Write(ref _clusterChecked, 1);
    }

    private static long ExpiryMs(DateTimeOffset expiresAt) =>
        expiresAt == AIBudgetCheck.Never ? 0 : Math.Max(1, expiresAt.ToUnixTimeMilliseconds());

    private long RetentionMs => (long)_options.ReservationRetention.TotalMilliseconds;

    private long RecordTtl(DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        var holdFor = expiresAt is { } e && e > now ? e - now : TimeSpan.Zero;
        return (long)(holdFor + _options.ReservationRetention).TotalMilliseconds;
    }

    // Limits too large to store are treated as no limit.
    internal static long ToUnits(decimal amount) =>
        amount >= long.MaxValue / UnitsPerCurrency
            ? long.MaxValue
            : (long)decimal.Round(amount * UnitsPerCurrency, MidpointRounding.AwayFromZero);

    private static decimal FromUnits(RedisResult value) =>
        value.IsNull ? 0 : long.Parse((string)value!, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) / UnitsPerCurrency;
}

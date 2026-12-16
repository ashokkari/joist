using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Joist.AI.Budgets.Internal;

/// <summary>A budget that applies to a call: the store check plus what it describes.</summary>
internal sealed record BudgetSlot(AIBudgetCheck Check, AIBudgetLevel Level, AIBudgetPeriod Period, string? Tenant, string? User);

/// <summary>State of one admitted call, from before it is sent until its usage is recorded.</summary>
internal sealed class CallLease
{
    public required AIUsageScope? Scope { get; init; }
    public required AIBudgetReservation Reservation { get; init; }
    public required IReadOnlyList<BudgetSlot> Slots { get; init; }
    public required ChatOptions? Options { get; init; }
    public required string? Model { get; init; }
    public required AIModelPrice? Price { get; init; }
    public required bool UsedFallback { get; init; }
    public required long EstimatedInputTokens { get; init; }
    public required bool Streaming { get; init; }
    public required long StartTimestamp { get; init; }
}

/// <summary>Prices, admits and records model calls. Shared by every <see cref="BudgetChatClient"/> of a service provider.</summary>
internal sealed class AIBudgetEngine
{
    private static readonly Meter s_meter = new("Joist.AI.Budgets", typeof(AIBudgetEngine).Assembly.GetName().Version?.ToString());
    private static readonly Counter<long> s_tokens = s_meter.CreateCounter<long>("joist.ai.tokens", "{token}", "Tokens used by model calls.");
    private static readonly Counter<double> s_cost = s_meter.CreateCounter<double>("joist.ai.cost", null, "Estimated cost of model calls, in the price table's currency.");
    private static readonly Counter<long> s_refused = s_meter.CreateCounter<long>("joist.ai.calls.refused", "{call}", "Model calls refused by a budget or call limit.");

    private readonly AIBudgetOptions _options;
    private readonly IAIUsageStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, bool> _unpricedModelsLogged = new(StringComparer.OrdinalIgnoreCase);

    public AIBudgetEngine(AIBudgetOptions options, IAIUsageStore store, TimeProvider? time = null, ILogger? logger = null)
    {
        options.Validate();
        _options = options;
        _store = store;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
    }

    public async ValueTask<CallLease> BeginAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options, ChatClientMetadata? metadata, bool streaming, CancellationToken cancellationToken)
    {
        var messageList = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var scope = AIUsageScope.Current;
        var model = options?.ModelId ?? metadata?.DefaultModelId;
        var slots = SlotsFor(scope?.Tenant, scope?.User, _time.GetUtcNow());

        var usedFallback = false;
        if (_options.FallbackModel is { } fallback
            && !string.Equals(model, fallback, StringComparison.OrdinalIgnoreCase)
            && await IsNearLimitAsync(slots, cancellationToken).ConfigureAwait(false))
        {
            options = options?.Clone() ?? new ChatOptions();
            options.ModelId = fallback;
            model = fallback;
            usedFallback = true;
        }

        var price = FindPrice(model);
        var inputTokens = EstimateInputTokens(messageList);

        scope?.Admit(Fingerprint(model, messageList), _options.MaxCallsPerScope, _options.MaxIdenticalCallsPerScope);

        AIBudgetReservation reservation;
        try
        {
            var outputTokens = options?.MaxOutputTokens ?? _options.DefaultReservedOutputTokens;
            var estimate = price?.Calculate(inputTokens, 0, outputTokens) ?? 0m;
            reservation = await _store.TryReserveAsync(slots.Select(s => s.Check).ToList(), estimate, cancellationToken).ConfigureAwait(false);
            if (!reservation.Succeeded)
            {
                var slot = slots.First(s => s.Check == reservation.RejectedBy);
                var budget = ToUsage(slot, reservation.RejectedBalance);
                s_refused.Add(1, new KeyValuePair<string, object?>("reason", nameof(AIUsageLimitReason.BudgetExceeded)));
                throw new AIUsageLimitException(
                    AIUsageLimitReason.BudgetExceeded,
                    string.Create(CultureInfo.InvariantCulture,
                        $"The {budget.Name} has {budget.Remaining:0.####} left of {budget.Limit:0.####}, and this call is estimated to cost up to {estimate:0.####}. It resets at {budget.ResetsAt:u}."),
                    budget);
            }
        }
        catch (Exception ex)
        {
            scope?.Complete(null);
            if (ex is AIUsageLimitException { Reason: not AIUsageLimitReason.BudgetExceeded } limit)
            {
                s_refused.Add(1, new KeyValuePair<string, object?>("reason", limit.Reason.ToString()));
            }

            throw;
        }

        return new CallLease
        {
            Scope = scope,
            Reservation = reservation,
            Slots = slots,
            Options = options,
            Model = model,
            Price = price,
            UsedFallback = usedFallback,
            EstimatedInputTokens = inputTokens,
            Streaming = streaming,
            StartTimestamp = Stopwatch.GetTimestamp(),
        };
    }

    public async ValueTask FailAsync(CallLease lease)
    {
        lease.Scope?.Complete(null);
        await _store.ReleaseAsync(lease.Reservation, CancellationToken.None).ConfigureAwait(false);
    }

    public async ValueTask CompleteAsync(CallLease lease, UsageDetails? usage, string? responseModel, long outputCharacters)
    {
        var estimated = usage?.InputTokenCount is null || usage.OutputTokenCount is null;
        var input = usage?.InputTokenCount ?? lease.EstimatedInputTokens;
        var output = usage?.OutputTokenCount ?? CharactersToTokens(outputCharacters);
        var cached = usage?.CachedInputTokenCount ?? 0;

        var model = responseModel ?? lease.Model;
        var price = responseModel is not null && _options.Prices.TryFind(responseModel, out var responsePrice) ? responsePrice : lease.Price;
        var cost = price?.Calculate(input, cached, output) ?? 0m;

        var scope = lease.Scope;
        var record = new AIUsageRecord
        {
            Model = model,
            Tenant = scope?.Tenant,
            User = scope?.User,
            Feature = scope?.Feature,
            InputTokens = input,
            CachedInputTokens = cached,
            OutputTokens = output,
            Cost = cost,
            IsEstimated = estimated,
            UsedFallbackModel = lease.UsedFallback,
            Streaming = lease.Streaming,
            Duration = Stopwatch.GetElapsedTime(lease.StartTimestamp),
        };

        await _store.CommitAsync(lease.Reservation, cost, CancellationToken.None).ConfigureAwait(false);
        scope?.Complete(record);

        var modelTag = new KeyValuePair<string, object?>("model", model);
        var featureTag = new KeyValuePair<string, object?>("feature", record.Feature);
        s_tokens.Add(input, modelTag, featureTag, new KeyValuePair<string, object?>("token.type", "input"));
        s_tokens.Add(output, modelTag, featureTag, new KeyValuePair<string, object?>("token.type", "output"));
        s_cost.Add((double)cost, modelTag, featureTag);

        if (_options.OnUsage is { } onUsage)
        {
            try
            {
                await onUsage(record, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "OnUsage failed for a call to {Model}.", model);
            }
        }

        await RaiseAlertsAsync(lease.Slots).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<AIBudgetUsage>> GetUsageAsync(string? tenant, string? user, CancellationToken cancellationToken)
    {
        var slots = SlotsFor(tenant, user, _time.GetUtcNow());
        var result = new List<AIBudgetUsage>(slots.Count);
        foreach (var slot in slots)
        {
            var balance = await _store.GetBalanceAsync(slot.Check.Key, cancellationToken).ConfigureAwait(false);
            result.Add(ToUsage(slot, balance));
        }

        return result;
    }

    private async ValueTask RaiseAlertsAsync(IReadOnlyList<BudgetSlot> slots)
    {
        foreach (var slot in slots)
        {
            var balance = await _store.GetBalanceAsync(slot.Check.Key, CancellationToken.None).ConfigureAwait(false);
            if (balance.Spent < slot.Check.Limit * (decimal)_options.AlertAt
                || !await _store.TrySetFlagAsync(slot.Check.Key + ":alerted", slot.Check.ResetsAt, CancellationToken.None).ConfigureAwait(false))
            {
                continue;
            }

            var usage = ToUsage(slot, balance);
            _logger.LogWarning(
                "AI budget alert: the {Budget} has spent {Spent} of {Limit} ({Percent:P0}). It resets at {ResetsAt:u}.",
                usage.Name, usage.Spent, usage.Limit, slot.Check.Limit == 0 ? 1 : (double)(usage.Spent / usage.Limit), usage.ResetsAt);

            if (_options.OnBudgetAlert is { } onAlert)
            {
                try
                {
                    await onAlert(new AIBudgetAlert(usage, _options.AlertAt), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "OnBudgetAlert failed for the {Budget}.", usage.Name);
                }
            }
        }
    }

    private async ValueTask<bool> IsNearLimitAsync(IReadOnlyList<BudgetSlot> slots, CancellationToken cancellationToken)
    {
        foreach (var slot in slots)
        {
            var balance = await _store.GetBalanceAsync(slot.Check.Key, cancellationToken).ConfigureAwait(false);
            if (balance.Spent + balance.Reserved >= slot.Check.Limit * (decimal)_options.FallbackAt)
            {
                return true;
            }
        }

        return false;
    }

    private AIModelPrice? FindPrice(string? model)
    {
        if (_options.Prices.TryFind(model, out var price))
        {
            return price;
        }

        if (_options.RequirePrices)
        {
            throw new InvalidOperationException(model is null
                ? "Joist.AI.Budgets can't tell which model this call uses, so it can't price it. Set ChatOptions.ModelId, or set RequirePrices = false to allow unpriced calls."
                : $"Model '{model}' has no price, so Joist.AI.Budgets can't check this call against budgets. Add it with options.Prices.Add(\"{model}\", input, output), or set RequirePrices = false to allow unpriced calls.");
        }

        var key = model ?? "(unknown)";
        if (_unpricedModelsLogged.TryAdd(key, true))
        {
            _logger.LogWarning("Model {Model} has no price. Its calls cost 0 and aren't limited by budgets.", key);
        }

        return null;
    }

    private List<BudgetSlot> SlotsFor(string? tenant, string? user, DateTimeOffset now)
    {
        var slots = new List<BudgetSlot>(6);
        Add(slots, _options.Total, AIBudgetLevel.Total, null, null, "total", now);
        if (tenant is not null)
        {
            var t = Escape(tenant);
            Add(slots, _options.LimitsForTenant(tenant), AIBudgetLevel.Tenant, tenant, null, $"tenant:{t}", now);
            if (user is not null)
            {
                Add(slots, _options.PerUser, AIBudgetLevel.User, tenant, user, $"user:{t}:{Escape(user)}", now);
            }
        }

        return slots;
    }

    private static void Add(List<BudgetSlot> slots, AIBudgetLimits limits, AIBudgetLevel level, string? tenant, string? user, string prefix, DateTimeOffset now)
    {
        var utc = now.UtcDateTime;
        if (limits.PerDay is { } perDay)
        {
            var start = utc.Date;
            var key = string.Create(CultureInfo.InvariantCulture, $"joist-ai:{prefix}:day:{start:yyyy-MM-dd}");
            slots.Add(new BudgetSlot(new AIBudgetCheck(key, perDay, new DateTimeOffset(start.AddDays(1), TimeSpan.Zero)), level, AIBudgetPeriod.Day, tenant, user));
        }

        if (limits.PerMonth is { } perMonth)
        {
            var start = new DateTime(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var key = string.Create(CultureInfo.InvariantCulture, $"joist-ai:{prefix}:month:{start:yyyy-MM}");
            slots.Add(new BudgetSlot(new AIBudgetCheck(key, perMonth, new DateTimeOffset(start.AddMonths(1), TimeSpan.Zero)), level, AIBudgetPeriod.Month, tenant, user));
        }
    }

    private static AIBudgetUsage ToUsage(BudgetSlot slot, AIBudgetBalance balance) =>
        new(slot.Level, slot.Period, slot.Tenant, slot.User, balance.Spent, balance.Reserved, slot.Check.Limit, slot.Check.ResetsAt);

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static long EstimateInputTokens(IReadOnlyList<ChatMessage> messages)
    {
        long characters = 0;
        foreach (var message in messages)
        {
            characters += message.Text.Length + 16; // role and message framing
        }

        return CharactersToTokens(characters);
    }

    internal static long CharactersToTokens(long characters) => (characters + 3) / 4;

    private static string Fingerprint(string? model, IReadOnlyList<ChatMessage> messages)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, model ?? string.Empty);
        foreach (var message in messages)
        {
            Append(hash, message.Role.Value);
            foreach (var content in message.Contents)
            {
                Append(hash, content.GetType().Name);
                Append(hash, content is TextContent text ? text.Text : content is FunctionResultContent result ? result.CallId : string.Empty);
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void Append(IncrementalHash hash, string value)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData([0]);
    }
}

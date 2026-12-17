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

// A budget that applies to a call: what the store checks (for a soft limit, with AIBudgetCheck.NoLimit),
// the configured limit, and what the budget describes.
internal sealed record BudgetSlot(
    AIBudgetCheck Check,
    decimal Limit,
    bool Soft,
    AIBudgetLevel Level,
    AIBudgetPeriod Period,
    string? Tenant,
    string? User,
    string? Subject,
    string? AttributeName);

/// <summary>Who a call is for, from the current <see cref="AIUsageScope"/>.</summary>
internal readonly record struct CallContext(string? Tenant, string? User, string? Feature, IReadOnlyDictionary<string, string> Attributes)
{
    private static readonly IReadOnlyDictionary<string, string> s_none = new Dictionary<string, string>();

    public static CallContext From(AIUsageScope? scope) =>
        new(scope?.Tenant, scope?.User, scope?.Feature, scope?.Attributes ?? s_none);
}

/// <summary>State of one admitted call, from before it is sent until its usage is recorded.</summary>
internal sealed class CallLease
{
    private int _settled;

    public required AIUsageScope? Scope { get; init; }
    public required CallContext Context { get; init; }
    public required AIBudgetReservation Reservation { get; init; }

    /// <summary>The store holding the reservation: the configured one, the local fallback, or null when the call was let through unreserved.</summary>
    public required IAIUsageStore? Store { get; init; }
    public required IReadOnlyList<BudgetSlot> Slots { get; init; }
    public required ChatOptions? Options { get; init; }
    public required string? Model { get; init; }
    public required string? RequestedModel { get; init; }
    public required AIModelPrice? Price { get; init; }
    public required bool UsedFallback { get; init; }
    public required long EstimatedInputTokens { get; init; }
    public required decimal EstimatedCost { get; init; }
    public required bool Streaming { get; init; }
    public required long StartTimestamp { get; init; }

    /// <summary>True the first time only, so a call is committed or released once.</summary>
    public bool TrySettle() => Interlocked.Exchange(ref _settled, 1) == 0;
}

/// <summary>Prices, admits and records model calls. Shared by every <see cref="BudgetChatClient"/> of a service provider.</summary>
internal sealed class AIBudgetEngine
{
    private static readonly Meter s_meter = new("Joist.AI.Budgets", typeof(AIBudgetEngine).Assembly.GetName().Version?.ToString());
    private static readonly Counter<long> s_tokens = s_meter.CreateCounter<long>("joist.ai.tokens", "{token}", "Tokens used by model calls.");
    private static readonly Counter<double> s_cost = s_meter.CreateCounter<double>("joist.ai.cost", null, "Estimated cost of model calls, in the price table's currency.");
    private static readonly Counter<long> s_refused = s_meter.CreateCounter<long>("joist.ai.calls.refused", "{call}", "Model calls refused by a budget, a call limit or an unavailable store.");
    private static readonly Counter<long> s_fallbacks = s_meter.CreateCounter<long>("joist.ai.fallbacks", "{call}", "Model calls switched to a cheaper fallback model.");
    private static readonly UpDownCounter<long> s_activeReservations = s_meter.CreateUpDownCounter<long>("joist.ai.reservations.active", "{reservation}", "Reservations held by calls still running in this process.");
    private static readonly Counter<long> s_recovered = s_meter.CreateCounter<long>("joist.ai.reservations.recovered", "{reservation}", "Expired reservations released, left behind by calls that never ended.");
    private static readonly Counter<long> s_storeErrors = s_meter.CreateCounter<long>("joist.ai.store.errors", "{error}", "Budget store operations that failed.");
    private static readonly Histogram<double> s_utilization = s_meter.CreateHistogram<double>("joist.ai.budget.utilization", null, "Share of a budget spent, after each call (1 = the limit).");

    private readonly AIBudgetOptions _options;
    private readonly IAIUsageStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly IReadOnlyList<AIFallbackTier> _tiers;
    private readonly IReadOnlyList<double> _alertThresholds;
    private readonly ConcurrentDictionary<string, bool> _unpricedModelsLogged = new(StringComparer.OrdinalIgnoreCase);
    private InMemoryAIUsageStore? _localFallback;
    private long _nextRecoveryTicks;

    public AIBudgetEngine(AIBudgetOptions options, IAIUsageStore store, TimeProvider? time = null, ILogger? logger = null)
    {
        options.Validate();
        _options = options;
        _store = store;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _tiers = options.EffectiveFallbackTiers();
        _alertThresholds = options.EffectiveAlertThresholds();
    }

    private InMemoryAIUsageStore LocalFallback =>
        _localFallback ?? Interlocked.CompareExchange(ref _localFallback, new InMemoryAIUsageStore(_time), null) ?? _localFallback;

    public async ValueTask<CallLease> BeginAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options, ChatClientMetadata? metadata, bool streaming, CancellationToken cancellationToken)
    {
        var messageList = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var scope = AIUsageScope.Current;
        var context = CallContext.From(scope);
        var now = _time.GetUtcNow();
        await RecoverIfDueAsync(now).ConfigureAwait(false);

        var requested = options?.ModelId ?? metadata?.DefaultModelId;
        var model = requested;
        var baseSlots = SlotsFor(context, now);

        var usedFallback = false;
        if (_tiers.Count > 0 && await ChooseFallbackAsync(requested, baseSlots, messageList, options, now, cancellationToken).ConfigureAwait(false) is { } fallback)
        {
            options = options?.Clone() ?? new ChatOptions();
            options.ModelId = fallback;
            model = fallback;
            usedFallback = true;
            s_fallbacks.Add(1, new KeyValuePair<string, object?>("model.requested", requested), new KeyValuePair<string, object?>("model", fallback));
        }

        var slots = new List<BudgetSlot>(baseSlots);
        AddModelSlots(slots, model, now);

        var price = FindPrice(model);
        var inputTokens = EstimateInputTokens(messageList);

        scope?.Admit(Fingerprint(model, messageList), _options.MaxCallsPerScope, _options.MaxIdenticalCallsPerScope);

        AIBudgetReservation reservation;
        IAIUsageStore? holder;
        decimal estimate;
        try
        {
            var outputTokens = options?.MaxOutputTokens ?? _options.DefaultReservedOutputTokens;
            estimate = price?.Calculate(inputTokens, 0, outputTokens) ?? 0m;
            var request = new AIBudgetReservationRequest(slots.Select(s => s.Check).ToList(), estimate)
            {
                ExpiresAt = now + _options.ReservationTimeout,
            };

            (reservation, holder) = await ReserveAsync(request, cancellationToken).ConfigureAwait(false);
            if (!reservation.Succeeded)
            {
                var slot = slots.First(s => s.Check == reservation.RejectedBy);
                var budget = ToUsage(slot, reservation.RejectedBalance);
                s_refused.Add(1, new KeyValuePair<string, object?>("reason", nameof(AIUsageLimitReason.BudgetExceeded)));
                throw new AIUsageLimitException(
                    AIUsageLimitReason.BudgetExceeded,
                    string.Create(CultureInfo.InvariantCulture,
                        $"The {budget.Name} has {budget.Remaining:0.####} left of {budget.Limit + budget.TopUp:0.####}, and this call is estimated to cost up to {estimate:0.####}. {ResetText(budget)}"),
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

        if (holder is not null)
        {
            s_activeReservations.Add(1);
        }

        return new CallLease
        {
            Scope = scope,
            Context = context,
            Reservation = reservation,
            Store = holder,
            Slots = slots,
            Options = options,
            Model = model,
            RequestedModel = requested,
            Price = price,
            UsedFallback = usedFallback,
            EstimatedInputTokens = inputTokens,
            EstimatedCost = estimate,
            Streaming = streaming,
            StartTimestamp = Stopwatch.GetTimestamp(),
        };
    }

    public async ValueTask FailAsync(CallLease lease)
    {
        if (!lease.TrySettle())
        {
            return;
        }

        lease.Scope?.Complete(null);
        if (lease.Store is { } store)
        {
            s_activeReservations.Add(-1);
            await TryStoreAsync(() => store.ReleaseAsync(lease.Reservation, CancellationToken.None), "release").ConfigureAwait(false);
        }
    }

    public async ValueTask CompleteAsync(CallLease lease, UsageDetails? usage, string? responseModel, long outputCharacters, bool complete = true)
    {
        if (!lease.TrySettle())
        {
            return;
        }

        var estimated = usage?.InputTokenCount is null || usage.OutputTokenCount is null;
        var input = usage?.InputTokenCount ?? lease.EstimatedInputTokens;
        var output = usage?.OutputTokenCount ?? CharactersToTokens(outputCharacters);
        var cached = usage?.CachedInputTokenCount ?? 0;

        var model = responseModel ?? lease.Model;
        var price = responseModel is not null && _options.Prices.TryFind(responseModel, out var responsePrice) ? responsePrice : lease.Price;
        var cost = price?.Calculate(input, cached, output) ?? 0m;

        var context = lease.Context;
        var record = new AIUsageRecord
        {
            Model = model,
            RequestedModel = lease.RequestedModel,
            Tenant = context.Tenant,
            User = context.User,
            Feature = context.Feature,
            Attributes = context.Attributes,
            InputTokens = input,
            CachedInputTokens = cached,
            OutputTokens = output,
            Cost = cost,
            EstimatedCost = lease.EstimatedCost,
            IsEstimated = estimated,
            IsComplete = complete,
            UsedFallbackModel = lease.UsedFallback,
            Streaming = lease.Streaming,
            Duration = Stopwatch.GetElapsedTime(lease.StartTimestamp),
        };

        await CommitAsync(lease, cost).ConfigureAwait(false);
        lease.Scope?.Complete(record);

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
        var context = new CallContext(tenant, user, null, CallContext.From(null).Attributes);
        return await ReadAsync(SlotsFor(context, _time.GetUtcNow()), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<AIBudgetUsage>> GetUsageAsync(AIBudgetTarget target, CancellationToken cancellationToken) =>
        await ReadAsync(SlotsFor(target, _time.GetUtcNow()), cancellationToken).ConfigureAwait(false);

    public decimal? EstimateCost(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (!_options.Prices.TryFind(options?.ModelId, out var price))
        {
            return null;
        }

        var outputTokens = options?.MaxOutputTokens ?? _options.DefaultReservedOutputTokens;
        return price.Calculate(EstimateInputTokens(messages as IReadOnlyList<ChatMessage> ?? messages.ToList()), 0, outputTokens);
    }

    public async ValueTask<bool> CanAffordAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
    {
        var estimate = EstimateCost(messages, options);
        if (estimate is null)
        {
            return !_options.RequirePrices;
        }

        var now = _time.GetUtcNow();
        var slots = SlotsFor(CallContext.From(AIUsageScope.Current), now);
        AddModelSlots(slots, options?.ModelId, now);
        foreach (var slot in slots)
        {
            if (slot.Soft)
            {
                continue;
            }

            var balance = await _store.GetBalanceAsync(slot.Check.Key, cancellationToken).ConfigureAwait(false);
            if (balance.Spent + balance.Reserved + estimate > slot.Limit + balance.TopUp)
            {
                return false;
            }
        }

        return true;
    }

    public async ValueTask<bool> AddTopUpAsync(AIBudgetTarget target, AIBudgetPeriod period, decimal amount, string? operationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);
        var slot = SlotsFor(target, _time.GetUtcNow()).FirstOrDefault(s => s.Period == period)
            ?? throw new InvalidOperationException(
                $"There's no {AIBudgetText.Adjective(period)} budget configured for {Describe(target)}, so there's nothing to top up. Set a limit for it (0 works for prepaid credit).");
        return await _store.AddTopUpAsync(slot.Check.Key, amount, slot.Check.ResetsAt, operationId, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<int> RecoverExpiredReservationsAsync(CancellationToken cancellationToken)
    {
        var recovered = await _store.RecoverExpiredReservationsAsync(cancellationToken).ConfigureAwait(false);
        if (_localFallback is { } local)
        {
            recovered += await local.RecoverExpiredReservationsAsync(cancellationToken).ConfigureAwait(false);
        }

        if (recovered > 0)
        {
            s_recovered.Add(recovered);
            _logger.LogInformation("Released {Count} expired AI budget reservations left by calls that never ended.", recovered);
        }

        return recovered;
    }

    private async ValueTask<(AIBudgetReservation Reservation, IAIUsageStore? Holder)> ReserveAsync(AIBudgetReservationRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return (await _store.TryReserveAsync(request, cancellationToken).ConfigureAwait(false), _store);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var mode = _options.OnStoreFailure;
            s_storeErrors.Add(1, new KeyValuePair<string, object?>("operation", "reserve"), new KeyValuePair<string, object?>("handling", mode.ToString()));
            _logger.LogWarning(ex, "The AI budget store failed to reserve a call. Handling it with {Mode}.", mode);
            switch (mode)
            {
                case AIStoreFailureMode.FailOpen:
                    return (AIBudgetReservation.Accepted(request.Checks, 0), null);
                case AIStoreFailureMode.LocalFallback:
                    return (await LocalFallback.TryReserveAsync(request, cancellationToken).ConfigureAwait(false), LocalFallback);
                default:
                    throw new AIUsageLimitException(
                        AIUsageLimitReason.StoreUnavailable,
                        "The AI budget store can't be reached, so the call was refused rather than risk going over a budget. Set OnStoreFailure to change this.",
                        ex);
            }
        }
    }

    private async ValueTask CommitAsync(CallLease lease, decimal cost)
    {
        switch (lease.Store)
        {
            case null:
                // Let through while the store was down: add the cost if it is back.
                await TryStoreAsync(() => _store.CommitAsync(AIBudgetReservation.Accepted(lease.Reservation.Checks, 0), cost, CancellationToken.None), "commit").ConfigureAwait(false);
                break;
            case var store when ReferenceEquals(store, _store):
                s_activeReservations.Add(-1);
                await TryStoreAsync(() => store.CommitAsync(lease.Reservation, cost, CancellationToken.None), "commit").ConfigureAwait(false);
                break;
            case var local:
                s_activeReservations.Add(-1);
                await local.CommitAsync(lease.Reservation, cost, CancellationToken.None).ConfigureAwait(false);
                await TryStoreAsync(() => _store.CommitAsync(AIBudgetReservation.Accepted(lease.Reservation.Checks, 0), cost, CancellationToken.None), "commit").ConfigureAwait(false);
                break;
        }
    }

    // Commit and release run after the model call, which has happened either way: retry once, then log.
    // An unreleased reservation expires; a lost commit under-counts that call.
    private async ValueTask TryStoreAsync(Func<ValueTask> operation, string name)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await operation().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < 2)
            {
                _logger.LogDebug(ex, "AI budget store {Operation} failed; retrying once.", name);
            }
            catch (Exception ex)
            {
                s_storeErrors.Add(1, new KeyValuePair<string, object?>("operation", name), new KeyValuePair<string, object?>("handling", "dropped"));
                _logger.LogError(ex, "The AI budget store failed to {Operation} a call's reservation. The call's cost isn't counted in its budgets.", name);
                return;
            }
        }
    }

    private async ValueTask RecoverIfDueAsync(DateTimeOffset now)
    {
        var due = Interlocked.Read(ref _nextRecoveryTicks);
        if (now.UtcTicks < due
            || Interlocked.CompareExchange(ref _nextRecoveryTicks, now.UtcTicks + _options.ReservationRecoveryInterval.Ticks, due) != due)
        {
            return;
        }

        try
        {
            await RecoverExpiredReservationsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            s_storeErrors.Add(1, new KeyValuePair<string, object?>("operation", "recover"), new KeyValuePair<string, object?>("handling", "skipped"));
            _logger.LogWarning(ex, "Releasing expired AI budget reservations failed. It will be tried again.");
        }
    }

    private async ValueTask<string?> ChooseFallbackAsync(
        string? requested, List<BudgetSlot> baseSlots, IReadOnlyList<ChatMessage> messages, ChatOptions? options, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var slots = new List<BudgetSlot>(baseSlots);
        AddModelSlots(slots, requested, now);
        var utilization = await UtilizationAsync(slots, cancellationToken).ConfigureAwait(false);
        if (utilization <= 0)
        {
            return null;
        }

        var needs = RequiredCapabilities(messages, options);
        foreach (var tier in _tiers)
        {
            if (utilization < tier.At || (tier.Capabilities & needs) != needs)
            {
                continue;
            }

            // Already on this tier's model, or on a cheaper tier's model: keep it.
            if (_tiers.Any(t => t.At >= tier.At && string.Equals(t.Model, requested, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            return tier.Model;
        }

        return null;
    }

    private async ValueTask<double> UtilizationAsync(IReadOnlyList<BudgetSlot> slots, CancellationToken cancellationToken)
    {
        double highest = 0;
        foreach (var slot in slots)
        {
            AIBudgetBalance balance;
            try
            {
                balance = await _store.GetBalanceAsync(slot.Check.Key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                s_storeErrors.Add(1, new KeyValuePair<string, object?>("operation", "balance"), new KeyValuePair<string, object?>("handling", "skipped"));
                _logger.LogDebug(ex, "Reading an AI budget balance for fallback failed.");
                return 0;
            }

            highest = Math.Max(highest, Ratio(balance.Spent + balance.Reserved, slot.Limit + balance.TopUp));
        }

        return highest;
    }

    private static AIModelCapabilities RequiredCapabilities(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        var needs = AIModelCapabilities.None;
        if (options?.Tools is { Count: > 0 })
        {
            needs |= AIModelCapabilities.Tools;
        }

        if (options?.ResponseFormat is ChatResponseFormatJson { Schema: not null })
        {
            needs |= AIModelCapabilities.StructuredOutput;
        }

        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                var mediaType = content switch
                {
                    DataContent data => data.MediaType,
                    UriContent uri => uri.MediaType,
                    _ => null,
                };
                if (mediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
                {
                    needs |= AIModelCapabilities.Vision;
                }
            }
        }

        return needs;
    }

    private async ValueTask RaiseAlertsAsync(IReadOnlyList<BudgetSlot> slots)
    {
        foreach (var slot in slots)
        {
            AIBudgetBalance balance;
            try
            {
                balance = await _store.GetBalanceAsync(slot.Check.Key, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                s_storeErrors.Add(1, new KeyValuePair<string, object?>("operation", "balance"), new KeyValuePair<string, object?>("handling", "skipped"));
                _logger.LogDebug(ex, "Reading an AI budget balance for alerts failed.");
                return;
            }

            var ratio = Ratio(balance.Spent, slot.Limit + balance.TopUp);
            if (!double.IsInfinity(ratio))
            {
                s_utilization.Record(ratio,
                    new KeyValuePair<string, object?>("budget.level", slot.Level.ToString()),
                    new KeyValuePair<string, object?>("budget.period", slot.Period.ToString()));
            }

            foreach (var threshold in _alertThresholds)
            {
                if (ratio < threshold)
                {
                    break;
                }

                var flag = _options.AlertThresholds.Count == 0
                    ? slot.Check.Key + ":alerted"
                    : slot.Check.Key + ":alerted:" + threshold.ToString("0.####", CultureInfo.InvariantCulture);
                bool first;
                try
                {
                    first = await _store.TrySetFlagAsync(flag, slot.Check.ResetsAt, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Setting an AI budget alert flag failed.");
                    continue;
                }

                if (!first)
                {
                    continue;
                }

                var usage = ToUsage(slot, balance);
                _logger.LogWarning(
                    "AI budget alert: the {Budget} has spent {Spent} of {Limit} ({Percent:P0}). {Resets}",
                    usage.Name, usage.Spent, usage.Limit + usage.TopUp, ratio, ResetText(usage));

                if (_options.OnBudgetAlert is { } onAlert)
                {
                    try
                    {
                        await onAlert(new AIBudgetAlert(usage, threshold), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "OnBudgetAlert failed for the {Budget}.", usage.Name);
                    }
                }
            }
        }
    }

    private async ValueTask<IReadOnlyList<AIBudgetUsage>> ReadAsync(List<BudgetSlot> slots, CancellationToken cancellationToken)
    {
        var result = new List<AIBudgetUsage>(slots.Count);
        foreach (var slot in slots)
        {
            var balance = await _store.GetBalanceAsync(slot.Check.Key, cancellationToken).ConfigureAwait(false);
            result.Add(ToUsage(slot, balance));
        }

        return result;
    }

    private static double Ratio(decimal used, decimal limit) =>
        limit > 0 ? (double)(used / limit) : used > 0 ? double.PositiveInfinity : 0;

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

    private List<BudgetSlot> SlotsFor(CallContext context, DateTimeOffset now)
    {
        var slots = new List<BudgetSlot>(8);
        Add(slots, _options.Total, AIBudgetLevel.Total, null, null, null, null, "total", now);
        if (context.Tenant is { } tenant)
        {
            var t = Escape(tenant);
            Add(slots, _options.LimitsForTenant(tenant), AIBudgetLevel.Tenant, tenant, null, null, null, $"tenant:{t}", now);
            if (context.User is { } user)
            {
                Add(slots, _options.PerUser, AIBudgetLevel.User, tenant, user, null, null, $"user:{t}:{Escape(user)}", now);
            }
        }

        if (context.Feature is { } feature)
        {
            var f = Escape(feature);
            Add(slots, _options.Limits(AIBudgetLevel.Feature, null, feature, _options.PerFeature), AIBudgetLevel.Feature, null, null, feature, null, $"feature:{f}", now);
            if (context.Tenant is { } featureTenant)
            {
                Add(slots, _options.PerTenantFeature, AIBudgetLevel.TenantFeature, featureTenant, null, feature, null, $"tenant-feature:{Escape(featureTenant)}:{f}", now);
            }
        }

        foreach (var (name, limits) in _options.Attributes)
        {
            if (context.Attributes.TryGetValue(name, out var value))
            {
                AddAttribute(slots, name, value, limits, now);
            }
        }

        return slots;
    }

    private List<BudgetSlot> SlotsFor(AIBudgetTarget target, DateTimeOffset now)
    {
        var slots = new List<BudgetSlot>(5);
        switch (target.Level)
        {
            case AIBudgetLevel.Total:
                Add(slots, _options.Total, AIBudgetLevel.Total, null, null, null, null, "total", now);
                break;
            case AIBudgetLevel.Tenant:
                Add(slots, _options.LimitsForTenant(target.Tenant!), AIBudgetLevel.Tenant, target.Tenant, null, null, null, $"tenant:{Escape(target.Tenant!)}", now);
                break;
            case AIBudgetLevel.User:
                Add(slots, _options.PerUser, AIBudgetLevel.User, target.Tenant, target.User, null, null, $"user:{Escape(target.Tenant!)}:{Escape(target.User!)}", now);
                break;
            case AIBudgetLevel.Feature:
                Add(slots, _options.Limits(AIBudgetLevel.Feature, null, target.Subject!, _options.PerFeature), AIBudgetLevel.Feature, null, null, target.Subject, null, $"feature:{Escape(target.Subject!)}", now);
                break;
            case AIBudgetLevel.TenantFeature:
                Add(slots, _options.PerTenantFeature, AIBudgetLevel.TenantFeature, target.Tenant, null, target.Subject, null, $"tenant-feature:{Escape(target.Tenant!)}:{Escape(target.Subject!)}", now);
                break;
            case AIBudgetLevel.Model:
                AddModelSlots(slots, target.Subject, now);
                break;
            case AIBudgetLevel.Attribute:
                if (_options.Attributes.TryGetValue(target.AttributeName!, out var limits))
                {
                    AddAttribute(slots, target.AttributeName!, target.Subject!, limits, now);
                }

                break;
        }

        return slots;
    }

    private void AddModelSlots(List<BudgetSlot> slots, string? model, DateTimeOffset now)
    {
        if (model is null)
        {
            return;
        }

        // Budget models by their price entry, so dated versions share their family's budget.
        var subject = _options.Prices.TryFind(model, out var entry, out _) ? entry : model;
        var limits = _options.Limits(AIBudgetLevel.Model, null, subject, _options.PerModel);
        Add(slots, limits, AIBudgetLevel.Model, null, null, subject, null, $"model:{Escape(subject.ToLowerInvariant())}", now);
    }

    private void AddAttribute(List<BudgetSlot> slots, string name, string value, AIBudgetLimits defaults, DateTimeOffset now)
    {
        var limits = _options.Limits(AIBudgetLevel.Attribute, name, value, defaults);
        Add(slots, limits, AIBudgetLevel.Attribute, null, null, value, name, $"attr:{Escape(name.ToLowerInvariant())}:{Escape(value)}", now);
    }

    private void Add(
        List<BudgetSlot> slots, AIBudgetLimits limits, AIBudgetLevel level, string? tenant, string? user, string? subject, string? attributeName, string prefix, DateTimeOffset now)
    {
        if (limits.IsEmpty)
        {
            return;
        }

        var zone = limits.TimeZone ?? _options.TimeZone;
        var monthStart = limits.MonthStartsOnDay ?? _options.MonthStartsOnDay;
        foreach (var (period, limit) in limits.Periods())
        {
            var (label, resetsAt) = BudgetPeriods.Current(period, now, zone, _options.FirstDayOfWeek, monthStart);
            var check = new AIBudgetCheck($"joist-ai:{prefix}:{label}", limits.Soft ? AIBudgetCheck.NoLimit : limit, resetsAt);
            slots.Add(new BudgetSlot(check, limit, limits.Soft, level, period, tenant, user, subject, attributeName));
        }
    }

    private static AIBudgetUsage ToUsage(BudgetSlot slot, AIBudgetBalance balance) =>
        new(slot.Level, slot.Period, slot.Tenant, slot.User, balance.Spent, balance.Reserved, slot.Limit, slot.Check.ResetsAt)
        {
            Subject = slot.Subject,
            AttributeName = slot.AttributeName,
            TopUp = balance.TopUp,
            IsSoft = slot.Soft,
            Key = slot.Check.Key,
        };

    private static string ResetText(AIBudgetUsage budget) =>
        budget.Period == AIBudgetPeriod.Lifetime
            ? "It doesn't reset; add credit to continue."
            : string.Create(CultureInfo.InvariantCulture, $"It resets at {budget.ResetsAt:u}.");

    private static string Describe(AIBudgetTarget target) =>
        AIBudgetText.Describe(target.Level, AIBudgetPeriod.Day, target.Tenant, target.User, target.Subject, target.AttributeName)
            .Replace(" daily budget", string.Empty, StringComparison.Ordinal);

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

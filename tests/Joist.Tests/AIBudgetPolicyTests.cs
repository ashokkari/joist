using System.Runtime.CompilerServices;
using Joist.AI.Budgets;
using Joist.AI.Budgets.Internal;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;

namespace Joist.Tests;

/// <summary>Reservation lifecycle, budget dimensions and periods, credit, soft limits, fallback tiers and store failures.</summary>
public sealed class AIBudgetPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly ChatMessage[] Hello = [new(ChatRole.User, "Hello")];

    // "Hello" is about 6 input tokens; with the default 1,024 output tokens a gpt-test call reserves
    // 6 * 2 / 1M + 1,024 * 8 / 1M = 0.008204, and costs 1,000 * 2 / 1M + 500 * 8 / 1M = 0.006.
    private const decimal Reserve = 0.008204m;
    private const decimal Cost = 0.006m;

    private static AIBudgetOptions Options(Action<AIBudgetOptions>? configure = null)
    {
        var options = new AIBudgetOptions { MaxIdenticalCallsPerScope = null };
        options.Prices.Add("gpt-test", input: 2m, output: 8m);
        options.Prices.Add("gpt-mid", input: 1m, output: 4m);
        options.Prices.Add("gpt-cheap", input: 0.2m, output: 0.8m);
        configure?.Invoke(options);
        return options;
    }

    private static (BudgetChatClient Client, AIBudgetEngine Engine, FakeModel Model) Client(
        AIBudgetOptions options, IAIUsageStore? store = null, FakeTimeProvider? time = null, FakeModel? model = null)
    {
        time ??= new FakeTimeProvider(Now);
        model ??= new FakeModel();
        var engine = new AIBudgetEngine(options, store ?? new InMemoryAIUsageStore(time), time);
        return (new BudgetChatClient(model, engine), engine, model);
    }

    private static async Task<bool> TryCall(IChatClient client, ChatOptions? options = null)
    {
        try
        {
            await client.GetResponseAsync([new(ChatRole.User, "Hello")], options);
            return true;
        }
        catch (AIUsageLimitException)
        {
            return false;
        }
    }

    // ---- Reservation lifecycle -------------------------------------------------------------------------

    [Fact]
    public async Task An_expired_reservation_is_released_and_a_late_commit_only_adds_its_cost()
    {
        var time = new FakeTimeProvider(Now);
        var store = new InMemoryAIUsageStore(time);
        var check = new AIBudgetCheck("t", 1m, Now.AddDays(1));
        var reservation = await store.TryReserveAsync(new AIBudgetReservationRequest([check], 0.4m) { ExpiresAt = Now.AddMinutes(10) });

        Assert.Equal(0, await store.RecoverExpiredReservationsAsync());
        time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(1, await store.RecoverExpiredReservationsAsync());
        Assert.Equal(new AIBudgetBalance(0, 0), await store.GetBalanceAsync("t"));

        await store.CommitAsync(reservation, 0.3m);
        await store.CommitAsync(reservation, 0.3m);
        await store.ReleaseAsync(reservation);
        Assert.Equal(new AIBudgetBalance(0.3m, 0), await store.GetBalanceAsync("t"));
    }

    [Fact]
    public async Task Reserving_again_with_the_same_id_reserves_once_and_settling_twice_counts_once()
    {
        var store = new InMemoryAIUsageStore();
        var request = new AIBudgetReservationRequest([new AIBudgetCheck("t", 1m, DateTimeOffset.UtcNow.AddDays(1))], 0.4m);

        var first = await store.TryReserveAsync(request);
        var retry = await store.TryReserveAsync(request);
        Assert.True(first.Succeeded && retry.Succeeded);
        Assert.Equal(request.Id, retry.Id);
        Assert.Equal(new AIBudgetBalance(0, 0.4m), await store.GetBalanceAsync("t"));

        await store.CommitAsync(first, 0.25m);
        await store.CommitAsync(retry, 0.25m);
        await store.ReleaseAsync(first);
        Assert.Equal(new AIBudgetBalance(0.25m, 0), await store.GetBalanceAsync("t"));
    }

    [Fact]
    public async Task Another_process_releases_reservations_left_by_one_that_crashed()
    {
        var time = new FakeTimeProvider(Now);
        var store = new InMemoryAIUsageStore(time);
        var options = Options(o => o.Total.PerDay = 1m);
        var crashed = new AIBudgetEngine(options, store, time);
        var lease = await crashed.BeginAsync(Hello, null, new ChatClientMetadata("fake", null, "gpt-test"), streaming: false, default);
        var status = new AIBudgetStatus(crashed);
        Assert.Equal(Reserve, Assert.Single(await status.GetAsync()).Reserved);

        // The process dies without completing the call. Past the timeout, the next call anywhere releases it.
        time.Advance(options.ReservationTimeout + TimeSpan.FromSeconds(1));
        var (survivor, _, _) = Client(options, store, time);
        await survivor.GetResponseAsync(Hello);
        Assert.Equal(new AIBudgetUsage(AIBudgetLevel.Total, AIBudgetPeriod.Day, null, null, Cost, 0, 1m, new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero)) { Key = "joist-ai:total:day:2026-12-17" },
            Assert.Single(await status.GetAsync()));

        // If the call did finish after all, its cost is still added, once.
        await crashed.CompleteAsync(lease, new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 500 }, null, 0);
        await crashed.CompleteAsync(lease, new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 500 }, null, 0);
        Assert.Equal((2 * Cost, 0m), (Assert.Single(await status.GetAsync()).Spent, Assert.Single(await status.GetAsync()).Reserved));
    }

    // ---- Periods --------------------------------------------------------------------------------------

    [Fact]
    public void Periods_follow_the_time_zone_week_start_and_billing_day()
    {
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        // 10:00 in New York on the day clocks spring forward: that day is 23 hours long.
        var springForward = new DateTimeOffset(2026, 3, 8, 14, 0, 0, TimeSpan.Zero);
        var (day, dayEnd) = BudgetPeriods.Current(AIBudgetPeriod.Day, springForward, newYork, DayOfWeek.Monday, 1);
        Assert.Equal("day:2026-03-08@America%2FNew_York", day);
        Assert.Equal(new DateTimeOffset(2026, 3, 9, 4, 0, 0, TimeSpan.Zero), dayEnd);

        // Late evening in New York is already the next day in UTC.
        var evening = new DateTimeOffset(2026, 12, 18, 3, 30, 0, TimeSpan.Zero);
        Assert.Equal("day:2026-12-17@America%2FNew_York", BudgetPeriods.Current(AIBudgetPeriod.Day, evening, newYork, DayOfWeek.Monday, 1).Label);
        Assert.Equal("hour:2026-12-17T22@America%2FNew_York", BudgetPeriods.Current(AIBudgetPeriod.Hour, evening, newYork, DayOfWeek.Monday, 1).Label);

        // 2026-12-17 is a Thursday.
        Assert.Equal(("week:2026-12-14", new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero)), BudgetPeriods.Current(AIBudgetPeriod.Week, Now, TimeZoneInfo.Utc, DayOfWeek.Monday, 1));
        Assert.Equal("week:2026-12-13", BudgetPeriods.Current(AIBudgetPeriod.Week, Now, TimeZoneInfo.Utc, DayOfWeek.Sunday, 1).Label);

        // A billing month starting on the 20th.
        Assert.Equal(("month:2026-11-20", new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero)), BudgetPeriods.Current(AIBudgetPeriod.Month, Now, TimeZoneInfo.Utc, DayOfWeek.Monday, 20));
        Assert.Equal("month:2026-12", BudgetPeriods.Current(AIBudgetPeriod.Month, Now, TimeZoneInfo.Utc, DayOfWeek.Monday, 1).Label);
        Assert.Equal(("lifetime", AIBudgetCheck.Never), BudgetPeriods.Current(AIBudgetPeriod.Lifetime, Now, newYork, DayOfWeek.Monday, 1));
    }

    [Fact]
    public async Task Hourly_budgets_reset_every_hour()
    {
        var time = new FakeTimeProvider(Now);
        var (client, _, _) = Client(Options(o => o.PerTenant.PerHour = 0.01m), time: time);
        using var scope = AIUsageScope.Begin(tenant: "acme");

        Assert.True(await TryCall(client));
        Assert.False(await TryCall(client));
        time.Advance(TimeSpan.FromHours(1));
        Assert.True(await TryCall(client));
    }

    // ---- Budget dimensions ----------------------------------------------------------------------------

    [Fact]
    public async Task Feature_budgets_apply_across_tenants_and_can_be_overridden_per_feature()
    {
        var (client, engine, _) = Client(Options(o =>
        {
            o.PerFeature.PerDay = 1m;
            o.ForFeature("search", l => l.PerDay = 0.01m);
        }));

        using (AIUsageScope.Begin(tenant: "acme", feature: "search"))
        {
            Assert.True(await TryCall(client));
        }

        using (AIUsageScope.Begin(tenant: "globex", feature: "search"))
        {
            var ex = await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync(Hello));
            Assert.Equal((AIBudgetLevel.Feature, "search"), (ex.Budget!.Level, ex.Budget.Subject));
            Assert.Contains("feature 'search' daily budget", ex.Message);
        }

        using (AIUsageScope.Begin(tenant: "globex", feature: "chat"))
        {
            Assert.True(await TryCall(client));
        }

        var search = Assert.Single(await new AIBudgetStatus(engine).GetAsync(AIBudgetTarget.ForFeature("search")));
        Assert.Equal((Cost, 0.01m), (search.Spent, search.Limit));
    }

    [Fact]
    public async Task Project_agent_and_workflow_attributes_get_their_own_budgets()
    {
        var (client, engine, _) = Client(Options(o =>
        {
            o.PerAttribute("project").PerDay = 1m;
            o.ForAttribute("project", "alpha", l => l.PerDay = 0.01m);
            o.PerAttribute("agent").PerMonth = 5m;
        }));
        var alpha = new Dictionary<string, string> { ["Project"] = "alpha", ["agent"] = "researcher" };

        using (AIUsageScope.Begin(tenant: "acme", user: null, feature: null, alpha))
        {
            Assert.True(await TryCall(client));

            // Inner scopes inherit attributes.
            using var inner = AIUsageScope.Begin(feature: "summarize");
            var ex = await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync(Hello));
            Assert.Equal((AIBudgetLevel.Attribute, "project", "alpha"), (ex.Budget!.Level, ex.Budget.AttributeName, ex.Budget.Subject));
            Assert.Contains("project 'alpha' daily budget", ex.Message);
        }

        using (AIUsageScope.Begin(null, null, null, new Dictionary<string, string> { ["project"] = "beta" }))
        {
            Assert.True(await TryCall(client));
        }

        var agent = Assert.Single(await new AIBudgetStatus(engine).GetAsync(AIBudgetTarget.ForAttribute("agent", "researcher")));
        Assert.Equal((AIBudgetPeriod.Month, Cost), (agent.Period, agent.Spent));
    }

    [Fact]
    public async Task Model_budgets_group_dated_versions_under_their_price_entry()
    {
        var (client, engine, _) = Client(Options(o => o.ForModel("GPT-TEST", l => l.PerDay = 0.01m)));

        Assert.True(await TryCall(client, new ChatOptions { ModelId = "gpt-test-2026-01-01" }));
        var ex = await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync(Hello, new ChatOptions { ModelId = "gpt-test" }));
        Assert.Equal((AIBudgetLevel.Model, "gpt-test"), (ex.Budget!.Level, ex.Budget.Subject));

        // Other models have no budget.
        Assert.True(await TryCall(client, new ChatOptions { ModelId = "gpt-mid" }));
        Assert.Equal(Cost, Assert.Single(await new AIBudgetStatus(engine).GetAsync(AIBudgetTarget.ForModel("gpt-test"))).Spent);
    }

    [Fact]
    public async Task Tenant_feature_budgets_are_counted_per_tenant()
    {
        var (client, _, _) = Client(Options(o => o.PerTenantFeature.PerDay = 0.01m));

        foreach (var tenant in new[] { "acme", "globex" })
        {
            using var scope = AIUsageScope.Begin(tenant: tenant, feature: "search");
            Assert.True(await TryCall(client));
            Assert.False(await TryCall(client));
        }
    }

    // ---- Credit, soft limits and alerts --------------------------------------------------------------

    [Fact]
    public async Task Lifetime_budgets_with_top_ups_work_as_prepaid_credit()
    {
        var (client, engine, _) = Client(Options(o => o.PerTenant.Lifetime = 0m));
        var topUps = new AIBudgetTopUps(engine);
        using var scope = AIUsageScope.Begin(tenant: "acme");

        var empty = await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync(Hello));
        Assert.Contains("doesn't reset; add credit", empty.Message);

        Assert.True(await topUps.AddAsync(AIBudgetTarget.ForTenant("acme"), AIBudgetPeriod.Lifetime, 0.02m, operationId: "payment-1"));
        Assert.False(await topUps.AddAsync(AIBudgetTarget.ForTenant("acme"), AIBudgetPeriod.Lifetime, 0.02m, operationId: "payment-1"));

        Assert.True(await TryCall(client));
        Assert.True(await TryCall(client));
        Assert.False(await TryCall(client));

        var credit = Assert.Single(await new AIBudgetStatus(engine).GetAsync(AIBudgetTarget.ForTenant("acme")));
        Assert.Equal((AIBudgetPeriod.Lifetime, 2 * Cost, 0.02m, 0.02m - 2 * Cost, AIBudgetCheck.Never),
            (credit.Period, credit.Spent, credit.TopUp, credit.Remaining, credit.ResetsAt));

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            topUps.AddAsync(AIBudgetTarget.ForTenant("acme"), AIBudgetPeriod.Month, 1m).AsTask());
        Assert.Contains("no monthly budget configured for tenant 'acme'", missing.Message);
    }

    [Fact]
    public async Task A_top_up_raises_the_current_period_only()
    {
        var time = new FakeTimeProvider(Now);
        var (client, engine, _) = Client(Options(o => o.Total.PerDay = 0.01m), time: time);

        Assert.True(await TryCall(client));
        Assert.False(await TryCall(client));
        await new AIBudgetTopUps(engine).AddAsync(AIBudgetTarget.Total, AIBudgetPeriod.Day, 0.01m);
        Assert.True(await TryCall(client));

        time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(0m, Assert.Single(await new AIBudgetStatus(engine).GetAsync()).TopUp);
    }

    [Fact]
    public async Task Soft_limits_never_refuse_but_alert_at_each_threshold_including_past_the_limit()
    {
        var alerts = new List<AIBudgetAlert>();
        var (client, _, model) = Client(Options(o =>
        {
            o.PerTenant.PerDay = 0.01m;
            o.PerTenant.Soft = true;
            o.AlertThresholds.Add(0.5);
            o.AlertThresholds.Add(1.0);
            o.AlertThresholds.Add(2.0);
            o.OnBudgetAlert = (a, _) => { alerts.Add(a); return default; };
        }));
        using var scope = AIUsageScope.Begin(tenant: "acme");

        for (var i = 0; i < 3; i++)
        {
            Assert.True(await TryCall(client));
        }

        Assert.Equal(3, model.Calls);
        Assert.Equal([0.5, 1.0], alerts.Select(a => a.Threshold));
        Assert.Equal([false, true], alerts.Select(a => a.Exceeded));
        Assert.True(alerts[1].Budget.IsSoft);
    }

    // ---- Fallback tiers -------------------------------------------------------------------------------

    [Fact]
    public async Task Fallback_tiers_pick_the_cheapest_model_that_can_serve_the_call()
    {
        var time = new FakeTimeProvider(Now);
        var store = new InMemoryAIUsageStore(time);
        var (client, engine, model) = Client(Options(o =>
        {
            o.Total.PerDay = 1m;
            o.AddFallback(0.5, "gpt-mid");
            o.AddFallback(0.8, "gpt-cheap", AIModelCapabilities.None);
        }), store, time);
        var key = Assert.Single(await new AIBudgetStatus(engine).GetAsync()).Key;

        Assert.True(await TryCall(client));
        Assert.Equal("gpt-test", model.LastOptions?.ModelId ?? "gpt-test");

        await store.CommitAsync(AIBudgetReservation.Accepted([new AIBudgetCheck(key, 1m, Now.AddDays(1))], 0), 0.6m);
        Assert.True(await TryCall(client));
        Assert.Equal("gpt-mid", model.LastOptions!.ModelId);

        await store.CommitAsync(AIBudgetReservation.Accepted([new AIBudgetCheck(key, 1m, Now.AddDays(1))], 0), 0.25m);
        Assert.True(await TryCall(client));
        Assert.Equal("gpt-cheap", model.LastOptions!.ModelId);

        // A call with tools needs a model that has them: the economy tier can't, so the balanced tier serves it.
        Assert.True(await TryCall(client, new ChatOptions { Tools = [AIFunctionFactory.Create(() => 42, "answer")] }));
        Assert.Equal("gpt-mid", model.LastOptions!.ModelId);

        // A call that already asks for the economy model keeps it.
        Assert.True(await TryCall(client, new ChatOptions { ModelId = "gpt-cheap" }));
        Assert.Equal("gpt-cheap", model.LastOptions!.ModelId);
    }

    // ---- Store failures -------------------------------------------------------------------------------

    [Fact]
    public async Task Fail_closed_refuses_calls_while_the_store_is_down()
    {
        var time = new FakeTimeProvider(Now);
        var store = new FlakyStore(time) { FailReserve = true };
        var (client, _, model) = Client(Options(o => o.Total.PerDay = 1m), store, time);
        using var scope = AIUsageScope.Begin();

        var ex = await Assert.ThrowsAsync<AIUsageLimitException>(() => client.GetResponseAsync(Hello));
        Assert.Equal(AIUsageLimitReason.StoreUnavailable, ex.Reason);
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Equal(0, model.Calls);

        store.FailReserve = false;
        Assert.True(await TryCall(client));
    }

    [Fact]
    public async Task Fail_open_lets_calls_through_and_counts_them_once_the_store_answers()
    {
        // The store must share the engine's clock, or spending recorded for the fake day expires on the real one.
        var time = new FakeTimeProvider(Now);
        var store = new FlakyStore(time) { FailReserve = true };
        var (client, engine, model) = Client(Options(o => { o.Total.PerDay = 0.001m; o.OnStoreFailure = AIStoreFailureMode.FailOpen; }), store, time);

        Assert.True(await TryCall(client));
        Assert.True(await TryCall(client));
        Assert.Equal(2, model.Calls);
        Assert.Equal((2 * Cost, 0m), (Assert.Single(await new AIBudgetStatus(engine).GetAsync()).Spent, Assert.Single(await new AIBudgetStatus(engine).GetAsync()).Reserved));
    }

    [Fact]
    public async Task Local_fallback_enforces_limits_in_process_while_the_store_is_down()
    {
        var time = new FakeTimeProvider(Now);
        var store = new FlakyStore(time) { FailReserve = true, FailCommit = true };
        var (client, _, model) = Client(Options(o => { o.Total.PerDay = 0.01m; o.OnStoreFailure = AIStoreFailureMode.LocalFallback; }), store, time);

        Assert.True(await TryCall(client));
        Assert.False(await TryCall(client));
        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task A_failed_commit_does_not_fail_the_call_and_its_reservation_expires()
    {
        var time = new FakeTimeProvider(Now);
        var store = new FlakyStore(time) { FailCommit = true };
        var options = Options(o => o.Total.PerDay = 1m);
        var (client, engine, _) = Client(options, store, time);

        var response = await client.GetResponseAsync(Hello);
        Assert.Equal("ok", response.Text);
        Assert.Equal(Reserve, Assert.Single(await new AIBudgetStatus(engine).GetAsync()).Reserved);
        Assert.Equal(2, store.CommitAttempts);

        time.Advance(options.ReservationTimeout + TimeSpan.FromSeconds(1));
        Assert.Equal(1, await new AIBudgetStatus(engine).RecoverExpiredReservationsAsync());
        Assert.Equal(0m, Assert.Single(await new AIBudgetStatus(engine).GetAsync()).Reserved);
    }

    // ---- Streaming, records and estimates ------------------------------------------------------------

    [Fact]
    public async Task An_abandoned_stream_is_charged_as_incomplete_and_a_cancelled_one_is_released()
    {
        var records = new List<AIUsageRecord>();
        var time = new FakeTimeProvider(Now);
        var store = new InMemoryAIUsageStore(time);
        var (client, engine, _) = Client(Options(o => { o.Total.PerDay = 1m; o.OnUsage = (r, _) => { records.Add(r); return default; }; }), store, time);

        await foreach (var update in client.GetStreamingResponseAsync(Hello))
        {
            break;
        }

        var record = Assert.Single(records);
        Assert.Equal((false, true, true), (record.IsComplete, record.IsEstimated, record.Streaming));
        Assert.True(record.Cost > 0);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Hello, null, cts.Token))
            {
            }
        });

        var budget = Assert.Single(await new AIBudgetStatus(engine).GetAsync());
        Assert.Equal((record.Cost, 0m), (budget.Spent, budget.Reserved));
        Assert.Single(records);
    }

    [Fact]
    public async Task Usage_records_carry_the_requested_model_estimate_and_attributes()
    {
        var records = new List<AIUsageRecord>();
        var (client, _, _) = Client(Options(o =>
        {
            o.Total.PerDay = 1m;
            o.FallbackModel = "gpt-cheap";
            o.FallbackAt = 0.000001;
            o.OnUsage = (r, _) => { records.Add(r); return default; };
        }));

        using var scope = AIUsageScope.Begin("acme", "ann", "support", new Dictionary<string, string> { ["workflow"] = "triage" });
        await client.GetResponseAsync(Hello);
        await client.GetResponseAsync(Hello);

        Assert.Equal(("gpt-test", "gpt-test", false, Reserve), (records[0].Model, records[0].RequestedModel, records[0].UsedFallbackModel, records[0].EstimatedCost));
        Assert.Equal(("gpt-cheap", "gpt-test", true), (records[1].Model, records[1].RequestedModel, records[1].UsedFallbackModel));
        Assert.Equal("triage", records[1].Attributes["WORKFLOW"]);
    }

    [Fact]
    public async Task Estimates_match_the_reservation_and_can_afford_is_advisory()
    {
        var (client, engine, _) = Client(Options(o => o.Total.PerDay = 0.01m));
        var status = new AIBudgetStatus(engine);
        var gpt = new ChatOptions { ModelId = "gpt-test" };

        Assert.Equal(Reserve, status.EstimateCost(Hello, gpt));
        Assert.Null(status.EstimateCost(Hello, new ChatOptions { ModelId = "unknown" }));
        Assert.True(await status.CanAffordAsync(Hello, gpt));

        await client.GetResponseAsync(Hello);
        Assert.False(await status.CanAffordAsync(Hello, gpt));
        Assert.True(await status.CanAffordAsync(Hello, new ChatOptions { ModelId = "gpt-test", MaxOutputTokens = 100 }));
    }

    [Fact]
    public void Invalid_policies_are_rejected_at_startup()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Options(o => o.MonthStartsOnDay = 31).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Options(o => o.ForTenant("acme", l => l.MonthStartsOnDay = 0)).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Options(o => o.PerFeature.PerDay = -1).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Options(o => o.ReservationTimeout = TimeSpan.Zero).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Options(o => o.AlertThresholds.Add(0)).Validate());
        Assert.Throws<InvalidOperationException>(() => Options(o => o.AddFallback(0.8, "unpriced")).Validate());
    }

    // ---- Fakes ----------------------------------------------------------------------------------------

    /// <summary>Answers "ok" with 1,000 input and 500 output tokens, streaming "o", "k" and then usage.</summary>
    private sealed class FakeModel : IChatClient
    {
        private int _calls;

        public int Calls => _calls;

        public ChatOptions? LastOptions { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            LastOptions = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                ModelId = options?.ModelId ?? "gpt-test",
                Usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 500 },
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "o") { ModelId = "gpt-test" };
            yield return new ChatResponseUpdate(ChatRole.Assistant, "k");
            yield return new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 500 })] };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, "gpt-test") : null;

        public void Dispose()
        {
        }
    }

    /// <summary>An in-memory store whose reservations or commits can be made to fail, as when Redis is unreachable.</summary>
    private sealed class FlakyStore(TimeProvider? time = null) : IAIUsageStore
    {
        private readonly InMemoryAIUsageStore _inner = new(time);
        private int _commitAttempts;

        public bool FailReserve { get; set; }

        public bool FailCommit { get; set; }

        public int CommitAttempts => _commitAttempts;

        public ValueTask<AIBudgetReservation> TryReserveAsync(IReadOnlyList<AIBudgetCheck> checks, decimal amount, CancellationToken cancellationToken = default) =>
            FailReserve ? throw new TimeoutException("store down") : _inner.TryReserveAsync(checks, amount, cancellationToken);

        public ValueTask<AIBudgetReservation> TryReserveAsync(AIBudgetReservationRequest request, CancellationToken cancellationToken = default) =>
            FailReserve ? throw new TimeoutException("store down") : _inner.TryReserveAsync(request, cancellationToken);

        public ValueTask CommitAsync(AIBudgetReservation reservation, decimal actualAmount, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _commitAttempts);
            return FailCommit ? throw new TimeoutException("store down") : _inner.CommitAsync(reservation, actualAmount, cancellationToken);
        }

        public ValueTask ReleaseAsync(AIBudgetReservation reservation, CancellationToken cancellationToken = default) => _inner.ReleaseAsync(reservation, cancellationToken);

        public ValueTask<AIBudgetBalance> GetBalanceAsync(string key, CancellationToken cancellationToken = default) => _inner.GetBalanceAsync(key, cancellationToken);

        public ValueTask<bool> TrySetFlagAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) => _inner.TrySetFlagAsync(key, expiresAt, cancellationToken);

        public ValueTask<int> RecoverExpiredReservationsAsync(CancellationToken cancellationToken = default) => _inner.RecoverExpiredReservationsAsync(cancellationToken);
    }
}

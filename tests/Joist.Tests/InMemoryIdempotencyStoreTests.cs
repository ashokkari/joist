using Joist.AspNetCore.Idempotency;

namespace Joist.Tests;

public sealed class InMemoryIdempotencyStoreTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static IdempotencyRecord Record() => new() { Fingerprint = "fp", StatusCode = 201, Body = [1, 2, 3] };

    [Fact]
    public async Task Second_claim_sees_in_progress_then_completed()
    {
        var store = new InMemoryIdempotencyStore();

        Assert.Equal(IdempotencyStatus.Started, (await store.TryBeginAsync("k", "fp", TimeSpan.FromMinutes(1))).Status);
        Assert.Equal(IdempotencyStatus.InProgress, (await store.TryBeginAsync("k", "fp", TimeSpan.FromMinutes(1))).Status);

        await store.CompleteAsync("k", Record(), TimeSpan.FromHours(1));
        var result = await store.TryBeginAsync("k", "fp", TimeSpan.FromMinutes(1));

        Assert.Equal(IdempotencyStatus.Completed, result.Status);
        Assert.Equal(201, result.Record!.StatusCode);
    }

    [Fact]
    public async Task Lock_and_record_expire()
    {
        var time = new ManualTime();
        var store = new InMemoryIdempotencyStore(time);

        await store.TryBeginAsync("k", "fp", TimeSpan.FromMinutes(1));
        time.Now += TimeSpan.FromMinutes(2);
        Assert.Equal(IdempotencyStatus.Started, (await store.TryBeginAsync("k", "fp", TimeSpan.FromMinutes(1))).Status);

        await store.CompleteAsync("k", Record(), TimeSpan.FromHours(1));
        time.Now += TimeSpan.FromHours(2);
        Assert.Equal(IdempotencyStatus.Started, (await store.TryBeginAsync("k", "fp", TimeSpan.FromMinutes(1))).Status);
    }

    [Fact]
    public async Task Release_frees_the_key()
    {
        var store = new InMemoryIdempotencyStore();

        await store.TryBeginAsync("k", "fp", TimeSpan.FromMinutes(1));
        await store.ReleaseAsync("k");

        Assert.Equal(IdempotencyStatus.Started, (await store.TryBeginAsync("k", "fp", TimeSpan.FromMinutes(1))).Status);
    }
}

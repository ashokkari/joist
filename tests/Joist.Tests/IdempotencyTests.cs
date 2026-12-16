using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Joist.Tests;

public sealed class IdempotencyTests
{
    private sealed record ItemRequest(string Name);

    private sealed class Counter
    {
        public int Value;
    }

    private static Task<TestApp> StartAsync(Counter counter, TaskCompletionSource? entered = null, TaskCompletionSource? release = null) =>
        TestApp.StartAsync(
            s => s.AddJoist(),
            app =>
            {
                app.UseJoist();

                app.MapPost("/items", (ItemRequest request) =>
                {
                    var id = Interlocked.Increment(ref counter.Value);
                    return TypedResults.Created($"/items/{id}", new { id, request.Name });
                }).WithIdempotency();

                app.MapPost("/required", () => Interlocked.Increment(ref counter.Value))
                    .WithIdempotency(required: true);

                app.MapPost("/fails", int () =>
                {
                    Interlocked.Increment(ref counter.Value);
                    throw new InvalidOperationException("boom");
                }).WithIdempotency();

                app.MapPost("/slow", async () =>
                {
                    Interlocked.Increment(ref counter.Value);
                    entered!.SetResult();
                    await release!.Task;
                    return "done";
                }).WithIdempotency();

                app.MapPost("/plain", () => Interlocked.Increment(ref counter.Value));

                app.MapPost("/rejects", () =>
                {
                    var n = Interlocked.Increment(ref counter.Value);
                    return TypedResults.Conflict(new { attempt = n });
                }).WithIdempotency();
            });

    private static HttpRequestMessage Post(string path, string? key, object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body ?? new ItemRequest("widget")),
        };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return request;
    }

    [Fact]
    public async Task Client_errors_are_stored_and_replayed()
    {
        var counter = new Counter();
        await using var app = await StartAsync(counter);

        var first = await app.Client.SendAsync(Post("/rejects", "key-1"));
        var second = await app.Client.SendAsync(Post("/rejects", "key-1"));

        Assert.Equal(HttpStatusCode.Conflict, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(1, counter.Value);
    }

    [Fact]
    public async Task Key_header_sent_twice_is_rejected_with_400()
    {
        var counter = new Counter();
        await using var app = await StartAsync(counter);

        var request = Post("/items", "key-1");
        request.Headers.Add("Idempotency-Key", "key-2");
        var response = await app.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, counter.Value);
    }

    [Fact]
    public async Task Retry_with_same_key_replays_the_first_response()
    {
        var counter = new Counter();
        await using var app = await StartAsync(counter);

        var first = await app.Client.SendAsync(Post("/items", "key-1"));
        var second = await app.Client.SendAsync(Post("/items", "key-1"));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(1, counter.Value);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(first.Headers.Location, second.Headers.Location);
        Assert.Equal("application/json; charset=utf-8", second.Content.Headers.ContentType?.ToString());
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
    }

    [Fact]
    public async Task Different_keys_run_separately()
    {
        var counter = new Counter();
        await using var app = await StartAsync(counter);

        await app.Client.SendAsync(Post("/items", "a"));
        await app.Client.SendAsync(Post("/items", "b"));

        Assert.Equal(2, counter.Value);
    }

    [Fact]
    public async Task Same_key_with_a_different_body_is_rejected_with_422()
    {
        var counter = new Counter();
        await using var app = await StartAsync(counter);

        await app.Client.SendAsync(Post("/items", "key-1", new ItemRequest("one")));
        var second = await app.Client.SendAsync(Post("/items", "key-1", new ItemRequest("two")));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        Assert.Equal("application/problem+json", second.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1, counter.Value);
    }

    [Fact]
    public async Task Requests_without_a_key_run_normally_when_the_key_is_optional()
    {
        var counter = new Counter();
        await using var app = await StartAsync(counter);

        await app.Client.SendAsync(Post("/items", key: null));
        await app.Client.SendAsync(Post("/items", key: null));

        Assert.Equal(2, counter.Value);
    }

    [Fact]
    public async Task Missing_key_is_rejected_with_400_when_required()
    {
        var counter = new Counter();
        await using var app = await StartAsync(counter);

        var response = await app.Client.SendAsync(Post("/required", key: null));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, counter.Value);
    }

    [Fact]
    public async Task Too_long_key_is_rejected_with_400()
    {
        var counter = new Counter();
        await using var app = await StartAsync(counter);

        var response = await app.Client.SendAsync(Post("/items", new string('k', 300)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, counter.Value);
    }

    [Fact]
    public async Task Server_errors_are_not_stored_so_the_client_can_retry()
    {
        var counter = new Counter();
        await using var app = await StartAsync(counter);

        var first = await app.Client.SendAsync(Post("/fails", "key-1"));
        var second = await app.Client.SendAsync(Post("/fails", "key-1"));

        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, second.StatusCode);
        Assert.Equal(2, counter.Value);
    }

    [Fact]
    public async Task Concurrent_request_with_the_same_key_gets_409()
    {
        var counter = new Counter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartAsync(counter, entered, release);

        var first = app.Client.SendAsync(Post("/slow", "key-1"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await app.Client.SendAsync(Post("/slow", "key-1"));
        release.SetResult();

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.True(second.Headers.Contains("Retry-After"));
        Assert.Equal(HttpStatusCode.OK, (await first).StatusCode);
        Assert.Equal(1, counter.Value);
    }

    [Fact]
    public async Task Endpoints_without_idempotency_ignore_the_header()
    {
        var counter = new Counter();
        await using var app = await StartAsync(counter);

        await app.Client.SendAsync(Post("/plain", "key-1"));
        await app.Client.SendAsync(Post("/plain", "key-1"));

        Assert.Equal(2, counter.Value);
    }
}

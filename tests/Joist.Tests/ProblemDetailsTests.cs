using System.Net;
using System.Text.Json;
using Joist.AspNetCore.Problems;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Joist.Tests;

public sealed class ProblemDetailsTests
{
    private class DomainException(string message) : Exception(message);

    private sealed class OrderNotFoundException(int id) : DomainException($"Order {id} does not exist.");

    // Only the Problems package: proves it works on its own.
    private static Task<TestApp> StartAsync(Action<ProblemMappingOptions>? configure = null) =>
        TestApp.StartAsync(
            s => s.AddJoistProblemDetails(configure),
            app =>
            {
                app.UseExceptionHandler();
                app.MapGet("/missing", string () => throw new OrderNotFoundException(42));
                app.MapGet("/domain", string () => throw new DomainException("rule broken"));
                app.MapGet("/bug", string () => throw new InvalidOperationException("secret connection string"));
                app.MapGet("/custom", string () => throw new TimeoutException("upstream slow"));
            });

    internal static async Task<(HttpResponseMessage Response, JsonElement Body)> GetAsync(TestApp app, string path)
    {
        var response = await app.Client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrEmpty(text), $"{path} returned an empty body ({(int)response.StatusCode}).");
        return (response, JsonDocument.Parse(text).RootElement);
    }

    [Fact]
    public async Task Mapped_exception_becomes_problem_details()
    {
        await using var app = await StartAsync(o => o.Map<OrderNotFoundException>(StatusCodes.Status404NotFound, "Order not found"));

        var (response, body) = await GetAsync(app, "/missing");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(404, body.GetProperty("status").GetInt32());
        Assert.Equal("Order not found", body.GetProperty("title").GetString());
        Assert.Equal("Order 42 does not exist.", body.GetProperty("detail").GetString());
        Assert.Equal("GET /missing", body.GetProperty("instance").GetString());
        Assert.True(body.TryGetProperty("traceId", out _));
    }

    [Fact]
    public async Task Base_type_mapping_covers_subclasses_and_most_specific_wins()
    {
        await using var app = await StartAsync(o => o
            .Map<DomainException>(StatusCodes.Status422UnprocessableEntity)
            .Map<OrderNotFoundException>(StatusCodes.Status404NotFound));

        var (domainResponse, domainBody) = await GetAsync(app, "/domain");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, domainResponse.StatusCode);
        Assert.Equal("Unprocessable Entity", domainBody.GetProperty("title").GetString());
        Assert.Equal("rule broken", domainBody.GetProperty("detail").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(app, "/missing")).Response.StatusCode);
    }

    [Fact]
    public async Task Custom_factory_controls_the_problem()
    {
        await using var app = await StartAsync(o => o.Map<TimeoutException>((ex, _) => new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Title = "Try again later",
            Extensions = { ["retryable"] = true },
        }));

        var (response, body) = await GetAsync(app, "/custom");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(body.GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public async Task Unmapped_exception_is_a_generic_500_problem_without_internal_details()
    {
        await using var app = await StartAsync();

        var (response, body) = await GetAsync(app, "/bug");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("secret", body.GetRawText());
        Assert.False(body.TryGetProperty("detail", out _));
        Assert.Equal("GET /bug", body.GetProperty("instance").GetString());
    }

    [Fact]
    public async Task Exception_details_are_included_only_when_enabled()
    {
        await using var app = await StartAsync(o =>
        {
            o.IncludeExceptionDetails = true;
            o.Map<OrderNotFoundException>(StatusCodes.Status404NotFound);
        });

        var (_, unmapped) = await GetAsync(app, "/bug");
        var (_, mapped) = await GetAsync(app, "/missing");

        Assert.Equal(typeof(InvalidOperationException).FullName, unmapped.GetProperty("exceptionType").GetString());
        Assert.Equal(typeof(OrderNotFoundException).FullName, mapped.GetProperty("exceptionType").GetString());
    }
}
